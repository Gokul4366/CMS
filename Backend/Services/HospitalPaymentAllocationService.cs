using System;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Data;
using AuthDemo.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AuthDemo.Services;

// =====================================================
// PAYMENTS - HOSPITAL CASHFREE PAYMENT ALLOCATION
//
// 1. Independently verify Cashfree payment.
// 2. Validate original hospital merchant credentials.
// 3. Prevent duplicate payment allocation.
// 4. Support full and partial invoice payments.
// 5. Calculate outstanding invoice balance.
// 6. Maintain hospital and billing payment ledgers.
// 7. Update appointment payment status.
// 8. Preserve existing financial records.
//
// Callers must authorize hospital and branch access.
// =====================================================

public sealed class HospitalPaymentAllocationService
{
    private const string Provider = "Cashfree";
    private const string Currency = "INR";

    private readonly AppDbContext _db;
    private readonly HospitalCashfreeGatewayService _gateway;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<HospitalPaymentAllocationService>? _logger;
    private readonly IHostEnvironment? _environment;

    // =====================================================
    // PAYMENTS - DEPENDENCY INJECTION
    // =====================================================

    public HospitalPaymentAllocationService(
        AppDbContext db,
        HospitalCashfreeGatewayService gateway,
        IServiceScopeFactory? scopeFactory = null,
        ILogger<HospitalPaymentAllocationService>? logger = null,
        IConfiguration? configuration = null,
        IHostEnvironment? environment = null)
    {
        _db = db;
        _gateway = gateway;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _configuration = configuration;
        _environment = environment;
    }

    // =====================================================
    // PAYMENTS - VERIFY AND ALLOCATE CASHFREE ORDER
    //
    // Returns true when:
    //
    // 1. Payment was verified and allocated successfully.
    // 2. An exact completed allocation already exists.
    //
    // Returns false when:
    //
    // 1. Gateway verification fails.
    // 2. Payment identity does not match.
    // 3. Existing ledger records conflict.
    // 4. Invoice balance is insufficient.
    // 5. Manual reconciliation is required.
    // =====================================================

    public sealed record OrderVerificationResult(
        int StatusCode,
        string Status,
        string Message,
        string? PaymentStatus = null,
        string? LocalOrderId = null,
        string? GatewayPaymentId = null,
        string? Mode = null)
    {
        public bool IsAllocated => StatusCode == 200;
    }

    /// <summary>
    /// Verifies a Cashfree hospital payment order against the gateway and
    /// transactionally allocates any unique captured payment onto the invoice.
    /// </summary>
    public async Task<OrderVerificationResult> VerifyAndAllocateOrderAsync(
        HospitalPaymentOrder order,
        string? paymentId = null,
        CancellationToken cancellationToken = default)
    {
        if (order == null || order.HospitalId <= 0 || order.CashfreeCredentialId is null or <= 0 ||
            !IsValidVerifyIdentifier(order.GatewayOrderId) || order.Mode is not ("Test" or "Live") ||
            order.Currency != Currency || order.Amount <= 0m || decimal.Round(order.Amount, 2) != order.Amount)
        {
            return new(409, "ReviewRequired", "Invalid original Cashfree order identity.", LocalOrderId: order?.LocalOrderId);
        }

        if (!string.IsNullOrEmpty(paymentId) && !IsValidVerifyIdentifier(paymentId))
            return new(400, "BadRequest", "Invalid payment ID.", LocalOrderId: order.LocalOrderId);

        try
        {
            if (await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(l => l.HospitalPaymentOrderId == order.Id, cancellationToken))
                return new(409, "ReviewRequired", "Use payment link reconciliation for this order.", LocalOrderId: order.LocalOrderId);

            if (order.Status == "Captured")
            {
                if ((!string.IsNullOrEmpty(paymentId) && paymentId != order.GatewayPaymentId) ||
                    !await HasExactOrderAllocationAsync(order, cancellationToken))
                    return new(409, "ReviewRequired", "Captured order ledger mismatch.", LocalOrderId: order.LocalOrderId);

                return new(200, "AlreadyAllocated", "Payment already verified and allocated.", "Captured",
                    order.LocalOrderId, order.GatewayPaymentId, order.Mode);
            }

            if (order.Status == "ReviewRequired")
                return new(409, "ReviewRequired", "Resolve the existing manual review before allocation.", LocalOrderId: order.LocalOrderId);

            if (order.Status is not ("Creating" or "Pending" or "QrInitiating" or "QrIssued" or "Expired" or "Failed" or "TerminationRequested"))
                return new(409, "ReviewRequired", "Unsupported order state.", LocalOrderId: order.LocalOrderId);

            // Always discover all successful attempts; never select one arbitrarily.
            var payments = await _gateway.FetchOrderPaymentsAsync(order.HospitalId, order.Mode,
                order.GatewayOrderId!, order.CashfreeCredentialId.Value, cancellationToken);
            var matches = payments.EnumerateArray().Where(x => ReadJsonText(x, "payment_status") == "SUCCESS").ToList();
            if (matches.Count == 0)
                return new(409, "AwaitingPayment", "No successful gateway payment found yet.", LocalOrderId: order.LocalOrderId, Mode: order.Mode);
            if (matches.Count != 1)
                return new(409, "ReviewRequired", "Multiple successful gateway payments require review.", LocalOrderId: order.LocalOrderId);

            var discoveredId = ReadJsonText(matches[0], "cf_payment_id");
            if (!IsValidVerifyIdentifier(discoveredId) ||
                (!string.IsNullOrEmpty(paymentId) && paymentId != discoveredId) ||
                (!string.IsNullOrEmpty(order.GatewayPaymentId) && order.GatewayPaymentId != discoveredId))
                return new(409, "ReviewRequired", "Payment identity mismatch.", LocalOrderId: order.LocalOrderId);

            if (ReadJsonText(matches[0], "payment_currency") != Currency ||
                !matches[0].TryGetProperty("payment_amount", out var amount) ||
                amount.ValueKind != JsonValueKind.Number || !amount.TryGetDecimal(out var value) || value != order.Amount)
                return new(409, "ReviewRequired", "Payment currency or amount mismatch.", LocalOrderId: order.LocalOrderId);

            var allocated = await AllocateOrderAsync(order.HospitalId, order.Id, discoveredId!, cancellationToken);
            var current = await _db.HospitalPaymentOrders.AsNoTracking().SingleOrDefaultAsync(
                x => x.Id == order.Id && x.HospitalId == order.HospitalId, cancellationToken);
            if (current == null || current.GatewayPaymentId != discoveredId ||
                current.GatewayOrderId != order.GatewayOrderId || current.CashfreeCredentialId != order.CashfreeCredentialId ||
                current.Amount != order.Amount || current.Mode != order.Mode || current.BillingId != order.BillingId ||
                current.BranchId != order.BranchId || current.PatientId != order.PatientId ||
                !await HasExactOrderAllocationAsync(current, cancellationToken))
                return new(409, "ReviewRequired", "Payment not verified or safely allocated.", LocalOrderId: order.LocalOrderId);

            return new(200, allocated ? "Reconciled" : "AlreadyAllocated", "Payment verified and allocated.",
                "Captured", order.LocalOrderId, discoveredId, order.Mode);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger?.LogError(ex, "Hospital payment verification failed. HospitalId={HospitalId}, OrderId={OrderId}",
                order.HospitalId, order.Id);
            return new(502, "ReviewRequired", "Payment verification could not be completed.", LocalOrderId: order.LocalOrderId);
        }
    }

    public async Task<bool> HasExactOrderAllocationAsync(HospitalPaymentOrder order, CancellationToken ct = default)
    {
        if (!PaymentModePolicy.IsValidMode(order.Mode) || order.Status != "Captured" ||
            !IsValidVerifyIdentifier(order.GatewayPaymentId) || order.CashfreeCredentialId is null or <= 0 ||
            order.Currency != Currency)
            return false;

        var captures = await _db.HospitalPaymentTransactions.AsNoTracking()
            .Where(x => x.GatewayPaymentId == order.GatewayPaymentId).Take(2).ToListAsync(ct);
        var ledgers = await _db.BillingPaymentTransactions.AsNoTracking()
            .Where(x => x.PaymentMethod == Provider && x.ReferenceNumber == order.GatewayPaymentId)
            .Take(2).ToListAsync(ct);
        if (captures.Count != 1 || ledgers.Count != 1) return false;

        var c = captures[0];
        var l = ledgers[0];
        return c.HospitalId == order.HospitalId && c.HospitalPaymentOrderId == order.Id &&
            c.HospitalPaymentQrId == null && c.PaymentSource == "Order" && c.Status == "Captured" &&
            c.GatewayOrderId == order.GatewayOrderId && c.GatewayPaymentId == order.GatewayPaymentId &&
            c.Mode == order.Mode && c.BillingId == order.BillingId && c.Amount == order.Amount &&
            c.BillingPaymentTransactionId == l.Id && l.HospitalId == order.HospitalId &&
            l.BillingId == order.BillingId && l.BranchId == order.BranchId && l.Amount == order.Amount &&
            l.ReferenceNumber == order.GatewayPaymentId && l.Status == "Paid" && l.PaymentMethod == Provider;
    }

    private static bool IsValidVerifyIdentifier(string? id) => !string.IsNullOrWhiteSpace(id) &&
        id.Length <= 150 && id == id.Trim();

    private static string? ReadJsonText(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() :
            v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null;
    }

    public async Task<bool> AllocateOrderAsync(
        int hospitalId,
        long orderId,
        string paymentId,
        CancellationToken cancellationToken = default)
    {
        // =================================================
        // PAYMENTS - VALIDATE REQUEST
        // =================================================

        if (hospitalId <= 0 ||
            orderId <= 0 ||
            !IsValidGatewayId(paymentId))
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // =================================================
        // PAYMENTS - LOAD ORIGINAL PAYMENT ORDER
        //
        // Only Cashfree orders with a pinned merchant
        // credential may be allocated.
        //
        // Historical orders without Cashfree credentials
        // require separate reconciliation.
        // =================================================

        var snapshot = await _db.HospitalPaymentOrders
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.Id == orderId &&
                     x.HospitalId == hospitalId,
                cancellationToken);

        if (snapshot == null ||
            snapshot.CashfreeCredentialId is null or <= 0 ||
            string.IsNullOrWhiteSpace(
                snapshot.GatewayOrderId) ||
            !IsValidGatewayId(snapshot.GatewayOrderId) ||
            snapshot.Amount <= 0m ||
            decimal.Round(snapshot.Amount, 2) !=
                snapshot.Amount ||
            snapshot.Currency != Currency ||
            !PaymentModePolicy.IsValidMode(snapshot.Mode))
        {
            return false;
        }

        // Never replace an existing payment identity.

        if (!string.IsNullOrWhiteSpace(
                snapshot.GatewayPaymentId) &&
            snapshot.GatewayPaymentId != paymentId)
        {
            return false;
        }

        var credentialId =
            snapshot.CashfreeCredentialId.Value;

        // =================================================
        // PAYMENTS - VALIDATE ORIGINAL MERCHANT CREDENTIAL
        //
        // Hospital payments must never use CMS owner
        // credentials or another hospital's credentials.
        // =================================================

        var credential =
            await _db.CashfreeMerchantCredentials
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    x => x.Id == credentialId &&
                         x.HospitalId == hospitalId &&
                         x.MerchantType ==
                             CashfreeMerchantCredential
                                 .MerchantTypeHospital &&
                         x.Mode == snapshot.Mode,
                    cancellationToken);

        if (credential == null ||
            !credential.IsVerified ||
            !credential.HasStoredCredentials() ||
            !credential.MatchesHistoricalPayment(
                CashfreeMerchantCredential
                    .MerchantTypeHospital,
                hospitalId,
                snapshot.Mode))
        {
            return false;
        }

        // =================================================
        // PAYMENTS - INDEPENDENT CASHFREE VERIFICATION
        //
        // Verify the exact order, payment, amount,
        // currency and original merchant credential.
        //
        // Do not hold database locks while making
        // external Cashfree HTTP requests.
        // =================================================

        var verified =
            await _gateway.VerifyCapturedOrderPaymentAsync(
                hospitalId,
                snapshot.Mode,
                snapshot.GatewayOrderId,
                paymentId,
                snapshot.Amount,
                credentialId,
                cancellationToken);

        if (!verified)
            return false;

        // Both modes use the same allocation workflow, but sandbox money
        // must never reach an operational ledger. The server-side isolation
        // declaration identifies a dedicated test database, not a gateway mode.
        if (!PaymentModePolicy.CanAllocate(snapshot.Mode, credential.Mode,
                verified, credential.IsVerified, IsFinancialEnvironmentAllowed(snapshot.Mode)))
            return false;

        cancellationToken.ThrowIfCancellationRequested();

        // =================================================
        // PAYMENTS - START SERIALIZABLE TRANSACTION
        // =================================================

        await using var tx =
            await _db.Database.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken);

        // =================================================
        // PAYMENTS - LOCK HOSPITAL PAYMENT ORDER
        // =================================================

        var order = (await _db.HospitalPaymentOrders
            .FromSqlInterpolated(
                $@"SELECT *
                   FROM HospitalPaymentOrders
                   WHERE Id = {orderId}
                   AND HospitalId = {hospitalId}
                   FOR UPDATE")
            .ToListAsync(cancellationToken))
            .SingleOrDefault();

        if (order == null)
            return false;

        // Refresh tracked values before relying on the
        // order's current database state.

        await _db.Entry(order)
            .ReloadAsync(cancellationToken);

        // =================================================
        // PAYMENTS - REVALIDATE VERIFIED ORDER
        //
        // The order must not have changed while
        // Cashfree verification was in progress.
        // =================================================

        if (order.HospitalId != hospitalId ||
            order.CashfreeCredentialId != credentialId ||
            order.GatewayOrderId != snapshot.GatewayOrderId ||
            order.Amount != snapshot.Amount ||
            order.Mode != snapshot.Mode ||
            order.BillingId != snapshot.BillingId ||
            order.BranchId != snapshot.BranchId ||
            order.PatientId != snapshot.PatientId ||
            order.Currency != Currency ||
            order.Amount <= 0m ||
            string.IsNullOrWhiteSpace(
                order.GatewayOrderId) ||
            !PaymentModePolicy.IsValidMode(order.Mode))
        {
            return false;
        }

        // =================================================
        // PAYMENTS - CHECK EXISTING HOSPITAL TRANSACTIONS
        //
        // Detect duplicate records instead of silently
        // selecting the first matching transaction.
        // =================================================

        // Revalidate the original credential under the transaction for every
        // order (not only appointments). Rotation must not substitute keys.
        if (!IsFinancialEnvironmentAllowed(order.Mode) ||
            !await _db.CashfreeMerchantCredentials.AsNoTracking().AnyAsync(x =>
                x.Id == credentialId && x.HospitalId == hospitalId &&
                x.MerchantType == CashfreeMerchantCredential.MerchantTypeHospital &&
                x.Mode == order.Mode && x.IsVerified &&
                x.EncryptedAppId == credential.EncryptedAppId &&
                x.EncryptedSecretKey == credential.EncryptedSecretKey,
                cancellationToken))
            return false;

        // Link the existing appointment attempt, never create a second payment ledger.
        var appointmentAttempts = await _db.PatientAppointmentPayments
            .Where(x => x.HospitalLocalOrderId == order.LocalOrderId)
            .Take(2).ToListAsync(cancellationToken);
        if (appointmentAttempts.Count > 1)
            return false;

        var appointmentAttempt = appointmentAttempts.SingleOrDefault();
        // An appointment-specific order must have its durable attempt record.
        if (appointmentAttempt == null &&
            order.IdempotencyKey?.StartsWith("appt:", StringComparison.OrdinalIgnoreCase) == true)
            return false;

        if (appointmentAttempt != null)
        {
            await _db.Entry(appointmentAttempt).ReloadAsync(cancellationToken);
            if (_db.Entry(appointmentAttempt).State == EntityState.Detached ||
                !appointmentAttempt.HasPinnedContext ||
                appointmentAttempt.HospitalId != hospitalId ||
                appointmentAttempt.PatientId != order.PatientId ||
                appointmentAttempt.BranchId != order.BranchId ||
                appointmentAttempt.BillingId != order.BillingId ||
                appointmentAttempt.CashfreeCredentialId != credentialId ||
                appointmentAttempt.Mode != order.Mode ||
                appointmentAttempt.Amount != order.Amount ||
                appointmentAttempt.LocalOrderId != order.LocalOrderId ||
                appointmentAttempt.HospitalLocalOrderId != order.LocalOrderId ||
                appointmentAttempt.GatewayOrderId != order.GatewayOrderId ||
                (appointmentAttempt.GatewayPaymentId != null &&
                 appointmentAttempt.GatewayPaymentId != paymentId) ||
                appointmentAttempt.RequiresManualReview)
                return false;

            // Conservatively require the stored merchant mapping to remain valid.
            var pinnedMerchantAccount = appointmentAttempt.ProviderMerchantAccountId;
            if (!await _db.HospitalMerchantSettings.AsNoTracking().AnyAsync(x =>
                x.HospitalId == hospitalId && x.Provider == Provider &&
                x.Mode == order.Mode && x.IsCredentialVerified &&
                (pinnedMerchantAccount == null
                    ? x.ProviderMerchantAccountId == null
                    : x.ProviderMerchantAccountId == pinnedMerchantAccount),
                cancellationToken))
                return false;

            if (!await _db.Billings.AsNoTracking().AnyAsync(x =>
                x.Id == order.BillingId && x.HospitalId == hospitalId &&
                x.PatientId == order.PatientId && x.BranchId == order.BranchId &&
                x.AppointmentId == appointmentAttempt.AppointmentId && x.BillingType == "OP",
                cancellationToken) ||
                !await _db.Appointments.AsNoTracking().AnyAsync(x =>
                x.Id == appointmentAttempt.AppointmentId && x.HospitalId == hospitalId &&
                x.PatientId == order.PatientId && x.BranchId == order.BranchId &&
                x.Status != "Cancelled" && x.Status != "Canceled",
                cancellationToken))
                return false;
        }

        var existingCaptures =
            await _db.HospitalPaymentTransactions
                .AsNoTracking()
                .Where(x =>
                    x.GatewayPaymentId == paymentId)
                .Take(2)
                .ToListAsync(cancellationToken);

        // =================================================
        // PAYMENTS - CHECK EXISTING BILLING LEDGER
        // =================================================

        var existingLedgers =
            await _db.BillingPaymentTransactions
                .AsNoTracking()
                .Where(x =>
                    x.ReferenceNumber == paymentId &&
                    x.PaymentMethod == Provider)
                .Take(2)
                .ToListAsync(cancellationToken);

        if (existingCaptures.Count > 1 ||
            existingLedgers.Count > 1)
        {
            // Duplicate financial records require
            // manual review.

            return false;
        }

        var existingCapture =
            existingCaptures.SingleOrDefault();

        var existingLedger =
            existingLedgers.SingleOrDefault();

        // =================================================
        // PAYMENTS - IDEMPOTENT PAYMENT ALLOCATION
        //
        // A repeated webhook or recovery attempt must
        // not create a second payment transaction.
        // =================================================

        if (existingCapture != null ||
            existingLedger != null)
        {
            var exactAllocation =
                existingCapture != null &&
                existingLedger != null &&

                existingCapture.HospitalPaymentOrderId ==
                    order.Id &&

                existingCapture.HospitalPaymentQrId ==
                    null &&

                existingCapture.PaymentSource == "Order" &&

                existingCapture.HospitalId == hospitalId &&

                existingCapture.BillingId ==
                    order.BillingId &&

                existingCapture.GatewayOrderId ==
                    order.GatewayOrderId &&

                existingCapture.GatewayPaymentId ==
                    paymentId &&

                existingCapture.Mode == order.Mode &&

                existingCapture.Status == "Captured" &&

                existingCapture.Amount == order.Amount &&

                existingCapture.BillingPaymentTransactionId ==
                    existingLedger.Id &&

                existingLedger.HospitalId == hospitalId &&

                existingLedger.BillingId == order.BillingId &&

                existingLedger.BranchId == order.BranchId &&

                existingLedger.PaymentMethod == Provider &&

                existingLedger.ReferenceNumber == paymentId &&

                existingLedger.Amount == order.Amount &&

                existingLedger.Status == "Paid" &&

                order.Status == "Captured" &&

                order.GatewayPaymentId == paymentId;

            if (!exactAllocation)
                return false;

            if (appointmentAttempt != null)
            {
                if (appointmentAttempt.HospitalPaymentTransactionId.HasValue &&
                    appointmentAttempt.HospitalPaymentTransactionId != existingCapture!.Id)
                    return false;
                CompleteAppointmentAttempt(appointmentAttempt, existingCapture!.Id,
                    paymentId, existingCapture.CapturedAt, DateTime.UtcNow);
                await _db.SaveChangesAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);

            await PublishCommittedAppointmentNotificationAsync(hospitalId, appointmentAttempt);
            return true;
        }

        // =================================================
        // PAYMENTS - PREVENT PAYMENT ID REPLACEMENT
        // =================================================

        if (appointmentAttempt != null &&
            (appointmentAttempt.AllocationCompleted ||
             appointmentAttempt.HospitalPaymentTransactionId.HasValue))
            return false;

        if (order.Status == "Captured" ||
            (!string.IsNullOrWhiteSpace(
                 order.GatewayPaymentId) &&
             order.GatewayPaymentId != paymentId))
        {
            return false;
        }

        // =================================================
        // PAYMENTS - PREVENT MULTIPLE CAPTURES PER ORDER
        // =================================================

        var orderAlreadyAllocated =
            await _db.HospitalPaymentTransactions
                .AsNoTracking()
                .AnyAsync(
                    x =>
                        x.HospitalPaymentOrderId == order.Id,
                    cancellationToken);

        if (orderAlreadyAllocated)
            return false;

        // =================================================
        // PAYMENTS - LOCK HOSPITAL INVOICE
        //
        // The invoice is locked before calculating
        // its outstanding balance.
        // =================================================

        var bill = (await _db.Billings
            .FromSqlInterpolated(
                $@"SELECT *
                   FROM Billings
                   WHERE Id = {order.BillingId}
                   AND HospitalId = {hospitalId}
                   FOR UPDATE")
            .ToListAsync(cancellationToken))
            .SingleOrDefault();

        if (bill == null)
            return false;

        await _db.Entry(bill)
            .ReloadAsync(cancellationToken);

        // =================================================
        // PAYMENTS - VALIDATE INVOICE OWNERSHIP
        // =================================================

        if (bill.HospitalId != hospitalId ||
            bill.BranchId != order.BranchId ||
            bill.PatientId != order.PatientId ||
            bill.TotalAmount <= 0m ||
            bill.Status is "Cancelled" or "Canceled" or "Voided")
        {
            return false;
        }

        // Never combine captured Test and Live payments on a single invoice.
        // Other payment methods still rely on deployment-level data isolation.
        if (await _db.HospitalPaymentTransactions.AsNoTracking().AnyAsync(x =>
            x.HospitalId == hospitalId && x.BillingId == bill.Id &&
            x.Mode != order.Mode, cancellationToken))
            return false;

        // =================================================
        // PAYMENTS - CALCULATE EXISTING PAID AMOUNT
        //
        // Include all successful payment methods:
        //
        // - Cashfree
        // - Cash
        // - Other historical payment methods
        //
        // Historical records must remain unchanged.
        // =================================================

        var paid =
            await _db.BillingPaymentTransactions
                .Where(x =>
                    x.BillingId == bill.Id &&
                    x.HospitalId == hospitalId &&
                    x.Status == "Paid")
                .SumAsync(
                    x => (decimal?)x.Amount,
                    cancellationToken)
            ?? 0m;

        // =================================================
        // PAYMENTS - CALCULATE COMPLETED REFUNDS
        //
        // Retain historical processed refund records.
        //
        // Cashfree successful refunds use SUCCESS.
        //
        // Pending or failed refunds must not be included.
        // =================================================

        var refunded =
            await _db.HospitalPaymentRefunds
                .Where(x =>
                    x.BillingId == bill.Id &&
                    x.HospitalId == hospitalId &&
                    (
                        x.Status == "processed" ||
                        x.Status == "SUCCESS"
                    ))
                .SumAsync(
                    x => (decimal?)x.Amount,
                    cancellationToken)
            ?? 0m;

        // =================================================
        // PAYMENTS - VALIDATE EXISTING FINANCIAL BALANCE
        // =================================================

        if (paid < 0m ||
            refunded < 0m ||
            refunded > paid)
        {
            order.Status = "ReviewRequired";

            await _db.SaveChangesAsync(
                cancellationToken);

            await tx.CommitAsync(
                cancellationToken);

            return false;
        }

        var netPaid = paid - refunded;

        var due = bill.TotalAmount - netPaid;

        // =================================================
        // PAYMENTS - PREVENT OVERPAYMENT ALLOCATION
        //
        // A payment may have succeeded externally while
        // another payment completed the invoice locally.
        //
        // Do not discard the captured funds or issue
        // an automatic refund here.
        //
        // Mark the order for manual reconciliation.
        // =================================================

        if (due <= 0m ||
            order.Amount > due)
        {
            order.Status = "ReviewRequired";

            await _db.SaveChangesAsync(
                cancellationToken);

            await tx.CommitAsync(
                cancellationToken);

            return false;
        }

        // =================================================
        // PAYMENTS - CREATE BILLING PAYMENT TRANSACTION
        // =================================================

        var now = DateTime.UtcNow;

        var ledger = new BillingPaymentTransaction
        {
            BillingId = bill.Id,

            HospitalId = hospitalId,

            BranchId = bill.BranchId,

            Amount = order.Amount,

            PaymentMethod = Provider,

            ReferenceNumber = paymentId,

            Status = "Paid",

            CreatedAt = now,

            PaidAt = now
        };

        _db.BillingPaymentTransactions.Add(ledger);

        // Save to obtain the generated billing
        // transaction ID.
        //
        // This remains inside the same SQL transaction.

        await _db.SaveChangesAsync(
            cancellationToken);

        // =================================================
        // PAYMENTS - CREATE HOSPITAL PAYMENT TRANSACTION
        // =================================================

        var hospitalTransaction =
            new HospitalPaymentTransaction
            {
                HospitalPaymentOrderId = order.Id,

                HospitalPaymentQrId = null,

                PaymentSource = "Order",

                HospitalId = hospitalId,

                BillingId = bill.Id,

                BillingPaymentTransactionId =
                    ledger.Id,

                GatewayPaymentId = paymentId,

                GatewayOrderId =
                    order.GatewayOrderId!,

                Amount = order.Amount,

                Mode = order.Mode,

                Status = "Captured",

                CapturedAt = now
            };

        _db.HospitalPaymentTransactions.Add(
            hospitalTransaction);

        // =================================================
        // PAYMENTS - UPDATE VERIFIED PAYMENT ORDER
        // =================================================

        order.GatewayPaymentId = paymentId;

        order.Status = "Captured";

        order.PaidAt ??= now;

        // =================================================
        // PAYMENTS - CALCULATE UPDATED INVOICE BALANCE
        // =================================================

        var totalPaid =
            netPaid + order.Amount;

        var remainingBalance =
            bill.TotalAmount - totalPaid;

        // =================================================
        // PAYMENTS - UPDATE FULL OR PARTIAL BILL STATUS
        // =================================================

        bill.Status = remainingBalance <= 0m
            ? "Paid"
            : "PartiallyPaid";

        // =================================================
        // PAYMENTS - DETERMINE PAYMENT MODE
        //
        // Cashfree only:
        //     Cashfree
        //
        // Cashfree plus cash or another payment method:
        //     Mixed
        //
        // Historical payment methods are retained.
        // =================================================

        var hasOtherPaymentMethods =
            await _db.BillingPaymentTransactions
                .AsNoTracking()
                .AnyAsync(
                    x =>
                        x.BillingId == bill.Id &&
                        x.HospitalId == hospitalId &&
                        x.Status == "Paid" &&
                        x.Amount > 0m &&
                        x.PaymentMethod != Provider,
                    cancellationToken);

        bill.PaymentMode =
            hasOtherPaymentMethods
                ? "Mixed"
                : Provider;

        // =================================================
        // PAYMENTS - UPDATE OP APPOINTMENT PAYMENT
        //
        // Preserve existing business logic:
        //
        // Only a fully paid OP invoice marks the
        // associated appointment as Paid.
        //
        // A partial payment must not confirm an
        // appointment prematurely.
        // =================================================

        if (bill.Status == "Paid" &&
            bill.BillingType == "OP")
        {
            var appointment =
                await _db.Appointments
                    .FirstOrDefaultAsync(
                        x =>
                            x.Id == bill.AppointmentId &&
                            x.HospitalId == hospitalId,
                        cancellationToken);

            if (appointment != null)
            {
                appointment.PaymentStatus = "Paid";

                appointment.PaymentMode =
                    bill.PaymentMode;

                if (string.IsNullOrWhiteSpace(appointment.TransactionId))
                    appointment.TransactionId = paymentId;

                appointment.PaymentDate ??= now;

                // Do not overwrite completed,
                // cancelled or other appointment states.

                if (appointment.Status == "Pending")
                {
                    appointment.Status = "Confirmed";
                }
            }
        }

        // =================================================
        // PAYMENTS - COMMIT ATOMIC FINANCIAL UPDATE
        //
        // The following changes must succeed together:
        //
        // 1. Billing payment transaction.
        // 2. Hospital payment transaction.
        // 3. Hospital payment order.
        // 4. Invoice payment status.
        // 5. Appointment payment status.
        //
        // An exception rolls back the SQL transaction.
        // =================================================

        await _db.SaveChangesAsync(
            cancellationToken);

        if (appointmentAttempt != null)
        {
            CompleteAppointmentAttempt(appointmentAttempt, hospitalTransaction.Id,
                paymentId, now, now);
            await _db.SaveChangesAsync(cancellationToken);
        }

        await tx.CommitAsync(
            cancellationToken);

        await PublishCommittedAppointmentNotificationAsync(hospitalId, appointmentAttempt);
        return true;
    }

    // =====================================================
    // PAYMENTS - CASHFREE QR ALLOCATION
    //
    // Preserve the existing public method for callers.
    //
    // Cashfree QR allocation must be linked to verified
    // gateway payment evidence and the correct hospital,
    // invoice, amount and merchant credential.
    //
    // Do not allocate legacy QR records without verified
    // Cashfree order/payment mapping.
    //
    // QR-specific integration remains pending.
    // =====================================================

    public Task<bool> AllocateQrAsync(
        int hospitalId,
        long qrId,
        string gatewayPaymentId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (hospitalId <= 0 ||
            qrId <= 0 ||
            !IsValidGatewayId(gatewayPaymentId))
        {
            return Task.FromResult(false);
        }

        // Fail closed until the Cashfree QR controller
        // and QR record mapping have been reviewed.

        return Task.FromResult(false);
    }

    // =====================================================
    // PAYMENTS - VALIDATE GATEWAY IDENTIFIER
    //
    // Never silently trim or modify gateway identifiers.
    // Reject invalid characters and excessive lengths.
    // =====================================================

    // Best-effort dashboard notification after a successful financial commit.
    // A separate scope avoids saving tracked financial entities or reusing the
    // completed transaction. A repeated allocation can retry a missing notice.
    private async Task PublishCommittedAppointmentNotificationAsync(
        int hospitalId, PatientAppointmentPayment? attempt)
    {
        if (attempt == null || attempt.HospitalId != hospitalId ||
            !IsFinancialEnvironmentAllowed(attempt.Mode) || !attempt.AllocationCompleted ||
            !attempt.GatewayPaymentVerified || attempt.Id <= 0)
            return;

        if (_scopeFactory == null)
        {
            _logger?.LogWarning("Payment committed; notification scope unavailable. HospitalId={HospitalId}, AttemptId={AttemptId}",
                hospitalId, attempt.Id);
            return;
        }

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var scope = _scopeFactory.CreateAsyncScope();
            var notifications = scope.ServiceProvider.GetRequiredService<NotificationService>();
            await notifications.PublishAppointmentPaymentAsync(hospitalId, attempt.Id, timeout.Token);
        }
        catch (Exception ex)
        {
            // Payment is already committed. Never return a financial failure
            // or automatically repeat the payment because notification failed.
            _logger?.LogWarning("Payment committed; notification attempt failed. HospitalId={HospitalId}, AttemptId={AttemptId}, ErrorType={ErrorType}",
                hospitalId, attempt.Id, ex.GetType().Name);
        }
    }

    // This is a deployment isolation safeguard, not a Test/Live selector.
    // Set both values only on a dedicated sandbox deployment. Live deployments
    // must omit them. Database names are arbitrary; CMSDB is valid for testing.
    // Separate database permissions and test-only data remain mandatory.
    public bool IsFinancialEnvironmentAllowed(string? mode) =>
        PaymentModePolicy.IsFinancialEnvironmentAllowed(_configuration, _db, mode, _environment);

    private static void CompleteAppointmentAttempt(
        PatientAppointmentPayment attempt, long transactionId,
        string paymentId, DateTime? capturedAt, DateTime now)
    {
        attempt.GatewayPaymentId = paymentId;
        attempt.GatewayStatus = "SUCCESS";
        attempt.GatewayPaymentVerified = true;
        attempt.GatewayPaymentVerifiedAtUtc ??= now;
        attempt.VerifiedPaymentAmount = attempt.Amount;
        attempt.MerchantIdentityVerified = true;
        attempt.MerchantIdentityVerifiedAtUtc ??= now;
        attempt.CapturedAt ??= capturedAt ?? now;
        attempt.HospitalPaymentTransactionId = transactionId;
        attempt.AllocationCompleted = true;
        attempt.AllocationCompletedAtUtc ??= now;
        attempt.Status = PatientAppointmentPayment.StatusCaptured;
        attempt.UpdatedAtUtc = now;
    }

    private static bool IsValidGatewayId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) ||
            value.Length > 150 ||
            value != value.Trim())
        {
            return false;
        }

        foreach (var character in value)
        {
            var valid =
                (character >= 'a' && character <= 'z') ||
                (character >= 'A' && character <= 'Z') ||
                (character >= '0' && character <= '9') ||
                character == '_' ||
                character == '-';

            if (!valid)
                return false;
        }

        return true;
    }
}