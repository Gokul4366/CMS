using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Data;
using AuthDemo.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AuthDemo.Services;

/// <summary>
/// Reconciles one already-captured Cashfree payment against a hospital invoice.
/// Supports normal checkout and dynamic UPI QR backed by HospitalPaymentOrders.
/// Does not create, capture, or refund a payment.
/// The caller must authorize hospital access; the background worker is trusted.
/// </summary>
public sealed class HospitalPaymentRecoveryExecutor
{
    private readonly AppDbContext _db;
    private readonly HospitalCashfreeGatewayService _gateway;
    private readonly HospitalPaymentAllocationService _allocation;
    private readonly HospitalPaymentRecoveryService _attempts;
    private readonly IConfiguration _configuration;
    private readonly ILogger<HospitalPaymentRecoveryExecutor> _logger;
    private readonly IHostEnvironment? _environment;

    public HospitalPaymentRecoveryExecutor(
        AppDbContext db,
        HospitalCashfreeGatewayService gateway,
        HospitalPaymentAllocationService allocation,
        HospitalPaymentRecoveryService attempts,
        IConfiguration configuration,
        ILogger<HospitalPaymentRecoveryExecutor> logger,
        IHostEnvironment? environment = null)
    {
        _db = db;
        _gateway = gateway;
        _allocation = allocation;
        _attempts = attempts;
        _configuration = configuration;
        _logger = logger;
        _environment = environment;
    }

    public sealed record RecoveryResult(
        string Status,
        string Message,
        long? AttemptId = null);

    // QR initiation states are order states, not a separate payment source.
    // A late successful payment may arrive after expiry or a failed local request.
    // Only gateway verification and the transactional allocator can establish
    // whether such a payment is safe to allocate. Never release funds here.
    private static bool IsRecoverableOrderState(string? status) =>
        status is "Creating" or "Pending" or "QrInitiating" or "QrIssued"
            or "Expired" or "Failed" or "TerminationRequested";

    private bool IsFinancialEnvironmentAllowed(string? mode) =>
        PaymentModePolicy.IsFinancialEnvironmentAllowed(_configuration, _db, mode, _environment);

    private async Task<RecoveryResult?> CheckExistingAllocationAsync(
        int hospitalId,
        string paymentSource,
        string gatewayPaymentId,
        long? orderId,
        long? qrId,
        CancellationToken cancellationToken)
    {
        var captures = await _db.HospitalPaymentTransactions
            .AsNoTracking()
            .Where(x => x.GatewayPaymentId == gatewayPaymentId)
            .Take(2).ToListAsync(cancellationToken);

        // Check the billing ledger independently: an orphan billing entry is a
        // conflict, not permission to insert a second payment allocation.
        var ledgers = await _db.BillingPaymentTransactions
            .AsNoTracking()
            .Where(x => x.PaymentMethod == "Cashfree" &&
                        x.ReferenceNumber == gatewayPaymentId)
            .Take(2).ToListAsync(cancellationToken);

        if (captures.Count > 1 || ledgers.Count > 1)
            return new("ReviewRequired", "Duplicate gateway payment records require manual review.");

        var capture = captures.SingleOrDefault();
        var ledger = ledgers.SingleOrDefault();

        if (capture == null && ledger == null)
            return null;

        if (capture == null || ledger == null)
            return new RecoveryResult(
                "ReviewRequired",
                "Only one payment ledger contains this gateway payment. Manual review required.");

        bool sameSource =
            capture.GatewayPaymentId == gatewayPaymentId &&
            capture.Amount > 0m &&
            capture.HospitalId == hospitalId &&
            capture.PaymentSource == paymentSource &&
            capture.HospitalPaymentOrderId == orderId &&
            capture.HospitalPaymentQrId == qrId &&
            capture.Status == "Captured" &&
            capture.BillingPaymentTransactionId == ledger.Id &&
            ledger.HospitalId == hospitalId &&
            ledger.BillingId == capture.BillingId &&
            ledger.PaymentMethod == "Cashfree" &&
            ledger.ReferenceNumber == gatewayPaymentId &&
            ledger.Status == "Paid" &&
            ledger.Amount == capture.Amount;

        if (!sameSource)
            return new RecoveryResult(
                "ReviewRequired",
                "Existing payment ledger conflicts with the requested hospital, source, or amount.");

        // Check the source row too, not just the two ledgers.
        if (paymentSource == "Order")
        {
            var order = await _db.HospitalPaymentOrders.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == orderId!.Value &&
                                           x.HospitalId == hospitalId,
                    cancellationToken);

            if (order == null || !order.CashfreeCredentialId.HasValue || order.CashfreeCredentialId.Value <= 0 || order.Status != "Captured" ||
                order.GatewayPaymentId != gatewayPaymentId ||
                order.BillingId != capture.BillingId ||
                order.GatewayOrderId != capture.GatewayOrderId ||
                order.Mode != capture.Mode ||
                order.Amount != capture.Amount ||
                order.BranchId != ledger.BranchId ||
                order.Currency != "INR" || !IsFinancialEnvironmentAllowed(order.Mode))
                return new RecoveryResult(
                    "ReviewRequired",
                    "Order state does not match the recorded capture.");

            var credential = await _db.CashfreeMerchantCredentials.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == order.CashfreeCredentialId.Value, cancellationToken);
            if (credential == null || !credential.IsVerified || !credential.HasStoredCredentials() ||
                !credential.MatchesHistoricalPayment(CashfreeMerchantCredential.MerchantTypeHospital,
                    hospitalId, order.Mode))
                return new("ReviewRequired", "Recorded capture has an invalid original merchant credential.");
        }

        return new RecoveryResult(
            "AlreadyAllocated",
            "Payment is already recorded consistently in both ledgers.");
    }

    public async Task<RecoveryResult> ExecuteAsync(
        int hospitalId,
        string paymentSource,
        string gatewayPaymentId,
        long? orderId = null,
        long? qrId = null,
        CancellationToken cancellationToken = default)
    {
        if (hospitalId <= 0 ||
            string.IsNullOrWhiteSpace(gatewayPaymentId) ||
            gatewayPaymentId.Length > 150 ||
            gatewayPaymentId != gatewayPaymentId.Trim() ||
            gatewayPaymentId.Any(char.IsControl) ||
            (paymentSource != "Order" && paymentSource != "Qr") ||
            (paymentSource == "Order" &&
                (!orderId.HasValue || orderId.Value <= 0 || qrId.HasValue)) ||
            (paymentSource == "Qr" &&
                (!qrId.HasValue || qrId.Value <= 0 || orderId.HasValue)))
            return new("ReviewRequired", "Invalid hospital, payment source, or gateway payment ID.");

        // New Cashfree dynamic QR payments MUST be recovered as Order, with
        // the numeric HospitalPaymentOrders.Id and no standalone QR ID.
        // Historical standalone QR rows remain manual-review only.
        if (paymentSource == "Qr")
            return new("ReviewRequired", "Standalone QR recovery requires manual review. New Cashfree QR payments use the Order source.");

        if (!_configuration.GetValue<bool>(
                "HospitalPaymentRecovery:AutomaticAllocationEnabled"))
            return new("Disabled", "Automatic payment allocation is disabled.");

        cancellationToken.ThrowIfCancellationRequested();

        var existing = await CheckExistingAllocationAsync(
            hospitalId, paymentSource, gatewayPaymentId,
            orderId, qrId, cancellationToken);
        if (existing != null)
            return existing;

        string mode;
        string gatewaySourceId;
        decimal amount;
        int? credentialId;
        // Retain the original billing identity for the post-verification check.
        // The allocator must also enforce these invariants inside its transaction.
        // Capture the original billing identity using the model type.
        var originalOrder = await _db.HospitalPaymentOrders.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == orderId!.Value &&
                                       x.HospitalId == hospitalId, cancellationToken);

        {
            var order = originalOrder;

            if (order == null || !PaymentModePolicy.IsValidMode(order.Mode) ||
                string.IsNullOrWhiteSpace(order.GatewayOrderId) ||
                order.Amount <= 0 || decimal.Round(order.Amount, 2) != order.Amount || order.Currency != "INR" ||
                !IsRecoverableOrderState(order.Status) ||
                (!string.IsNullOrWhiteSpace(order.GatewayPaymentId) &&
                 order.GatewayPaymentId != gatewayPaymentId))
                return new("ReviewRequired", "Order identity or state is inconsistent.");

            mode = order.Mode;
            gatewaySourceId = order.GatewayOrderId;
            amount = order.Amount;
            credentialId = order.CashfreeCredentialId;

        }

        if (!IsFinancialEnvironmentAllowed(mode))
            return new("ReviewRequired", "Original payment mode does not match the configured financial database.");

        // Fail closed for legacy rows without a pinned merchant credential.
        // They require manual reconciliation against the original merchant.
        if (!credentialId.HasValue || credentialId.Value <= 0)
            return new("ReviewRequired", "Original Cashfree merchant credential is not pinned.");

        var credential = await _db.CashfreeMerchantCredentials.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == credentialId.Value, cancellationToken);
        if (credential == null || !credential.IsVerified ||
            !credential.HasStoredCredentials() ||
            !credential.MatchesHistoricalPayment(
                CashfreeMerchantCredential.MerchantTypeHospital, hospitalId, mode))
            return new("ReviewRequired", "Original Cashfree merchant credential is invalid.");

        HospitalPaymentRecoveryAttempt? attempt;
        try
        {
            attempt = await _attempts.TryStartAttemptAsync(
                hospitalId, paymentSource, gatewayPaymentId,
                orderId, qrId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex,
                "Recovery attempt not eligible. HospitalId={HospitalId}, Source={Source}",
                hospitalId, paymentSource);
            // An allocation may have won the race before the attempt lock was taken.
            var concurrent = await CheckExistingAllocationAsync(hospitalId, paymentSource,
                gatewayPaymentId, orderId, qrId, cancellationToken);
            return concurrent ?? new("ReviewRequired", "Recovery attempt is not eligible; inspect attempt history.");
        }

        if (attempt == null)
            return new("Busy", "Another process is starting recovery for this payment.");

        bool allocationStarted = false;
        try
        {
            // Verify both order and payment with the pinned merchant, outside a DB transaction.
            bool verified = await _gateway.VerifyCapturedOrderPaymentAsync(
                hospitalId, mode, gatewaySourceId, gatewayPaymentId,
                amount, credentialId.Value, cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();

            if (!verified)
            {
                await _attempts.CompleteAttemptAsync(
                    attempt.Id, "ManualReview",
                    "Gateway capture, merchant, amount, or source identity could not be verified.",
                    cancellationToken);
                return new("ReviewRequired", "Cashfree verification did not match.", attempt.Id);
            }

            // Webhooks may have completed the same payment while the remote
            // verification was in flight. Do not allocate if either ledger
            // now contains the gateway payment ID.
            var afterVerification = await CheckExistingAllocationAsync(
                hospitalId, paymentSource, gatewayPaymentId,
                orderId, qrId, cancellationToken);

            if (afterVerification != null)
            {
                if (afterVerification.Status == "AlreadyAllocated")
                {
                    await _attempts.CompleteAttemptAsync(
                        attempt.Id, "Succeeded", cancellationToken: cancellationToken);
                    return new("AlreadyAllocated",
                        "Payment was allocated by another verified process.", attempt.Id);
                }

                await _attempts.CompleteAttemptAsync(
                    attempt.Id, "ManualReview", afterVerification.Message,
                    cancellationToken);
                return new("ReviewRequired", afterVerification.Message, attempt.Id);
            }

            // Re-read the source after the external gateway request. This is
            // a preliminary check, not a substitute for transactional checks
            // in the allocation service.
            var currentOrder = await _db.HospitalPaymentOrders.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == orderId!.Value &&
                                           x.HospitalId == hospitalId,
                    cancellationToken);

            if (currentOrder == null || originalOrder == null ||
                currentOrder.GatewayOrderId != gatewaySourceId ||
                currentOrder.Mode != mode || !IsFinancialEnvironmentAllowed(currentOrder.Mode) ||
                currentOrder.Amount != amount ||
                currentOrder.Currency != "INR" ||
                currentOrder.CashfreeCredentialId != credentialId ||
                currentOrder.BillingId != originalOrder.BillingId ||
                currentOrder.BranchId != originalOrder.BranchId ||
                currentOrder.PatientId != originalOrder.PatientId ||
                !IsRecoverableOrderState(currentOrder.Status) ||
                (!string.IsNullOrWhiteSpace(currentOrder.GatewayPaymentId) &&
                 currentOrder.GatewayPaymentId != gatewayPaymentId))
            {
                await _attempts.CompleteAttemptAsync(attempt.Id, "ManualReview",
                    "Order identity or state changed after gateway verification.",
                    cancellationToken);
                return new("ReviewRequired", "Order changed during recovery.", attempt.Id);
            }

            // A configuration change must not start a new allocation after disablement.
            if (!_configuration.GetValue<bool>("HospitalPaymentRecovery:AutomaticAllocationEnabled"))
            {
                await _attempts.CompleteAttemptAsync(attempt.Id, "Failed",
                    "Automatic allocation was disabled before allocation started.", cancellationToken);
                return new("Disabled", "Automatic payment allocation is disabled.", attempt.Id);
            }

            if (!IsFinancialEnvironmentAllowed(mode))
            {
                await _attempts.CompleteAttemptAsync(attempt.Id, "ManualReview",
                    "Financial database isolation changed before allocation.", cancellationToken);
                return new("ReviewRequired", "Financial database environment changed.", attempt.Id);
            }

            allocationStarted = true;
            bool allocated = await _allocation.AllocateOrderAsync(
                hospitalId, orderId!.Value, gatewayPaymentId, cancellationToken);

            // Confirm both committed ledgers even if the allocator reports success.
            var committed = await CheckExistingAllocationAsync(
                hospitalId, paymentSource, gatewayPaymentId,
                orderId, qrId, cancellationToken);

            if (committed?.Status == "AlreadyAllocated")
            {
                await _attempts.CompleteAttemptAsync(
                    attempt.Id, "Succeeded", cancellationToken: cancellationToken);
                return new(allocated ? "Succeeded" : "AlreadyAllocated",
                    "Verified Cashfree payment is recorded consistently in both ledgers.",
                    attempt.Id);
            }

            await _attempts.CompleteAttemptAsync(attempt.Id, "ManualReview",
                "Allocation could not be confirmed in both ledgers. Inspect before retrying.",
                cancellationToken);
            return new("ReviewRequired", "Verified payment requires manual reconciliation.", attempt.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Outcome could be uncertain if cancellation occurred during a commit.
            // Stale-attempt monitoring will flag this for manual review.
            throw;
        }
        catch (Exception ex) when (!allocationStarted &&
            (ex is System.Net.Http.HttpRequestException || ex is OperationCanceledException))
        {
            // Verification is read-only. A transport failure before allocation
            // can be retried without creating or capturing another payment.
            await _attempts.CompleteAttemptAsync(attempt.Id, "Failed",
                "Cashfree verification transport failed.", CancellationToken.None);
            return new("Failed", "Cashfree verification unavailable; retry policy applies.", attempt.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Payment recovery failed. HospitalId={HospitalId}, AttemptId={AttemptId}",
                hospitalId, attempt.Id);

            // A database commit might have succeeded before the exception.
            // Do not automatically retry an uncertain outcome.
            try
            {
                await _attempts.CompleteAttemptAsync(
                    attempt.Id, "ManualReview",
                    "Unexpected recovery error. Inspect gateway and both ledgers before retry.",
                    CancellationToken.None);
            }
            catch (Exception completionEx)
            {
                _logger.LogError(completionEx,
                    "Could not mark recovery attempt {AttemptId} for manual review",
                    attempt.Id);
            }

            return new("ReviewRequired",
                "Recovery outcome uncertain; manual review required.", attempt.Id);
        }
    }
}
