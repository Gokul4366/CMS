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
/// Tracks and controls hospital payment recovery attempts.
/// Does not create Cashfree payments, capture funds,
/// issue refunds, or allocate invoice payments.
/// </summary>
public sealed class HospitalPaymentRecoveryService
{
    private readonly AppDbContext _db;
    private readonly HospitalPaymentRecoveryLockService _lockService;
    private readonly ILogger<HospitalPaymentRecoveryService> _logger;

    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment? _environment;
    private readonly int _maxAttempts;
    private readonly int _initialRetryDelayMinutes;

    public HospitalPaymentRecoveryService(
        AppDbContext db,
        HospitalPaymentRecoveryLockService lockService,
        IConfiguration configuration,
        ILogger<HospitalPaymentRecoveryService> logger,
        IHostEnvironment? environment = null)
    {
        _db = db;
        _lockService = lockService;
        _logger = logger;
        _configuration = configuration;
        _environment = environment;

        _maxAttempts = Math.Clamp(
            configuration.GetValue<int?>(
                "HospitalPaymentRecovery:MaximumAttempts") ?? 5,
            1,
            10);

        _initialRetryDelayMinutes = Math.Clamp(
            configuration.GetValue<int?>(
                "HospitalPaymentRecovery:InitialRetryDelayMinutes") ?? 5,
            1,
            60);
    }

    /// <summary>
    /// Starts a recovery attempt under the MySQL advisory lock.
    ///
    /// Returns null when another process owns the lock.
    /// </summary>
    public async Task<HospitalPaymentRecoveryAttempt?>
        TryStartAttemptAsync(
            int hospitalId,
            string paymentSource,
            string gatewayPaymentId,
            long? orderId = null,
            long? qrId = null,
            CancellationToken cancellationToken = default)
    {
        ValidateRequest(
            hospitalId,
            paymentSource,
            gatewayPaymentId,
            orderId,
            qrId);

        await using var paymentLock =
            await _lockService.TryAcquireAsync(
                hospitalId,
                gatewayPaymentId,
                cancellationToken);

        if (paymentLock == null)
        {
            _logger.LogInformation(
                "Recovery attempt skipped because payment lock " +
                "is held. HospitalId={HospitalId}",
                hospitalId);

            return null;
        }

        var attempt = await StartAttemptAsync(
            hospitalId,
            paymentSource,
            gatewayPaymentId,
            orderId,
            qrId,
            cancellationToken);

        await paymentLock.CommitAsync(cancellationToken);

        return attempt;
    }

    private static void ValidateRequest(
        int hospitalId,
        string paymentSource,
        string gatewayPaymentId,
        long? orderId,
        long? qrId)
    {
        if (hospitalId <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(hospitalId));

        if (string.IsNullOrWhiteSpace(gatewayPaymentId) ||
            gatewayPaymentId.Length > 150 ||
            gatewayPaymentId != gatewayPaymentId.Trim() ||
            gatewayPaymentId.Any(char.IsControl))
        {
            throw new ArgumentException(
                "A valid gateway payment ID is required.",
                nameof(gatewayPaymentId));
        }

        if (paymentSource is not ("Order" or "Qr"))
        {
            throw new ArgumentException(
                "Payment source must be Order or Qr.",
                nameof(paymentSource));
        }

        if (paymentSource == "Order" &&
            (!orderId.HasValue ||
             orderId.Value <= 0 ||
             qrId.HasValue))
        {
            throw new ArgumentException(
                "Order recovery requires exactly one valid OrderId.");
        }

        if (paymentSource == "Qr")
            throw new InvalidOperationException("Cashfree QR recovery is not enabled yet.");
    }

    /// <summary>
    /// Creates a new attempt after the payment lock is acquired.
    /// </summary>
    private async Task<HospitalPaymentRecoveryAttempt>
        StartAttemptAsync(
            int hospitalId,
            string paymentSource,
            string gatewayPaymentId,
            long? orderId,
            long? qrId,
            CancellationToken cancellationToken)
    {
        // Never start recovery if this gateway payment
        // already has a captured transaction.
        var captured = await _db.HospitalPaymentTransactions
            .AsNoTracking()
            .AnyAsync(x =>
                x.GatewayPaymentId == gatewayPaymentId &&
                x.Status == "Captured",
                cancellationToken);

        if (captured)
        {
            throw new InvalidOperationException(
                "Gateway payment already has a captured " +
                "transaction. No recovery attempt is required.");
        }

        // Confirm that the source is from the requested hospital.
        // An existing different gateway ID is a conflict.
        if (paymentSource == "Order")
        {
            var order = await _db.HospitalPaymentOrders
                .AsNoTracking()
                .SingleOrDefaultAsync(x =>
                    x.Id == orderId!.Value &&
                    x.HospitalId == hospitalId,
                    cancellationToken);

            if (order == null ||
                string.IsNullOrWhiteSpace(order.GatewayOrderId) ||
                !PaymentModePolicy.IsValidMode(order.Mode) ||
                !order.CashfreeCredentialId.HasValue ||
                order.CashfreeCredentialId.Value <= 0 ||
                order.Amount <= 0 || order.Currency != "INR" ||
                order.Status is not ("Creating" or "Pending" or "QrInitiating" or "QrIssued" or "Expired" or "Failed" or "TerminationRequested"))
            {
                throw new InvalidOperationException(
                    "Hospital payment order is missing " +
                    "or has invalid gateway identity.");
            }

            if (!IsFinancialEnvironmentAllowed(order.Mode))
                throw new InvalidOperationException("Recovery mode does not match the configured financial database environment.");

            if (decimal.Round(order.Amount, 2) != order.Amount)
                throw new InvalidOperationException("Invalid order amount precision.");

            var credential = await _db.CashfreeMerchantCredentials.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == order.CashfreeCredentialId.Value,
                    cancellationToken);
            if (credential == null || !credential.IsVerified ||
                !credential.HasStoredCredentials() ||
                !credential.MatchesHistoricalPayment(
                    CashfreeMerchantCredential.MerchantTypeHospital, hospitalId, order.Mode))
                throw new InvalidOperationException("Original Cashfree merchant credential is invalid.");

            if (await _db.BillingPaymentTransactions.AsNoTracking().AnyAsync(x =>
                x.PaymentMethod == "Cashfree" && x.ReferenceNumber == gatewayPaymentId,
                cancellationToken))
                throw new InvalidOperationException("Existing billing ledger entry requires review.");

            if (!string.IsNullOrWhiteSpace(order.GatewayPaymentId) &&
                order.GatewayPaymentId != gatewayPaymentId)
            {
                throw new InvalidOperationException(
                    "Gateway payment ID conflicts with " +
                    "the existing order payment ID.");
            }
        }

        var history = await _db.HospitalPaymentRecoveryAttempts
            .AsNoTracking()
            .Where(x =>
                x.HospitalId == hospitalId &&
                x.GatewayPaymentId == gatewayPaymentId)
            .OrderByDescending(x => x.AttemptNumber)
            .ThenByDescending(x => x.Id)
            .FirstOrDefaultAsync(cancellationToken);

        if (history != null)
        {
            if (history.PaymentSource != paymentSource ||
                history.HospitalPaymentOrderId != orderId ||
                history.HospitalPaymentQrId != qrId)
            {
                throw new InvalidOperationException(
                    "Recovery source conflicts with " +
                    "previous attempt history.");
            }

            if (history.Status is
                "Processing" or "Succeeded" or "ManualReview")
            {
                throw new InvalidOperationException(
                    "Payment is processing, recovered, " +
                    "or awaiting manual review.");
            }

            if (history.Status != "Failed")
            {
                throw new InvalidOperationException(
                    "Previous recovery status is not eligible for retry.");
            }

            if (history.AttemptNumber >= _maxAttempts)
            {
                throw new InvalidOperationException(
                    "Maximum recovery attempts reached. " +
                    "Manual review is required.");
            }

            if (history.NextRetryAtUtc == null)
            {
                throw new InvalidOperationException(
                    "No automatic retry has been scheduled.");
            }

            if (history.NextRetryAtUtc > DateTime.UtcNow)
            {
                throw new InvalidOperationException(
                    "Scheduled retry time has not been reached.");
            }
        }

        var attempt = new HospitalPaymentRecoveryAttempt
        {
            HospitalId = hospitalId,
            PaymentSource = paymentSource,
            GatewayPaymentId = gatewayPaymentId,
            HospitalPaymentOrderId = orderId,
            HospitalPaymentQrId = qrId,

            AttemptNumber =
                (history?.AttemptNumber ?? 0) + 1,

            Status = "Processing",
            StartedAtUtc = DateTime.UtcNow,
            CompletedAtUtc = null,
            NextRetryAtUtc = null,
            ErrorMessage = null
        };

        _db.HospitalPaymentRecoveryAttempts.Add(attempt);

        await _db.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Recovery attempt {AttemptId} started. " +
            "HospitalId={HospitalId}, AttemptNumber={AttemptNumber}",
            attempt.Id,
            hospitalId,
            attempt.AttemptNumber);

        return attempt;
    }

    /// <summary>
    /// Completes an existing recovery attempt.
    ///
    /// Succeeded: payment was safely reconciled.
    /// Failed: retryable failure.
    /// ManualReview: unsafe or ambiguous outcome.
    /// </summary>
    public async Task CompleteAttemptAsync(
        long attemptId,
        string status,
        string? errorMessage = null,
        CancellationToken cancellationToken = default)
    {
        if (attemptId <= 0)
            throw new ArgumentOutOfRangeException(nameof(attemptId));

        if (status is not
            ("Succeeded" or "Failed" or "ManualReview"))
        {
            throw new ArgumentException(
                "Invalid recovery completion status.",
                nameof(status));
        }

        var attempt = await _db.HospitalPaymentRecoveryAttempts
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x => x.Id == attemptId,
                cancellationToken);

        if (attempt == null)
        {
            throw new InvalidOperationException(
                "Recovery attempt not found.");
        }

        // Normalize exhausted retries before checking idempotent completion.
        if (status == "Failed" && attempt.AttemptNumber >= _maxAttempts)
        {
            status = "ManualReview";
            errorMessage ??= "Maximum recovery attempts reached.";
        }

        // Repeated completion with the same outcome is harmless.
        if (attempt.Status == status)
            return;

        if (attempt.Status != "Processing")
        {
            throw new InvalidOperationException(
                "Only processing attempts can be completed.");
        }

        if (status == "Succeeded" && !await HasConfirmedAllocationAsync(attempt, cancellationToken))
            throw new InvalidOperationException("Recovery success requires matching committed Cashfree order and billing ledger evidence.");

        var now = DateTime.UtcNow;

        string? safeError = string.IsNullOrWhiteSpace(errorMessage)
            ? null
            : errorMessage.Length <= 2000
                ? errorMessage
                : errorMessage[..2000];

        DateTime? nextRetry = null;

        if (status == "Failed" &&
            attempt.AttemptNumber < _maxAttempts)
        {
            var multiplier = 1L << Math.Clamp(attempt.AttemptNumber - 1, 0, 20);

            var delay = Math.Min(
                1440L,
                _initialRetryDelayMinutes * multiplier);

            nextRetry = now.AddMinutes(delay);
        }

        var updated = await _db.HospitalPaymentRecoveryAttempts
            .Where(x =>
                x.Id == attemptId &&
                x.Status == "Processing")
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(x => x.Status, status)
                    .SetProperty(x => x.ErrorMessage, safeError)
                    .SetProperty(
                        x => x.CompletedAtUtc,
                        (DateTime?)now)
                    .SetProperty(
                        x => x.NextRetryAtUtc,
                        nextRetry),
                cancellationToken);

        if (updated != 1)
        {
            // A concurrent completion may already have recorded the same result.
            var currentStatus = await _db.HospitalPaymentRecoveryAttempts
                .AsNoTracking()
                .Where(x => x.Id == attemptId)
                .Select(x => x.Status)
                .SingleOrDefaultAsync(cancellationToken);

            if (currentStatus == status)
                return;

            throw new InvalidOperationException(
                "Recovery attempt was changed concurrently.");
        }

        _logger.LogInformation(
            "Recovery attempt {AttemptId} completed. " +
            "Status={Status}, NextRetryAtUtc={NextRetry}",
            attemptId,
            status,
            nextRetry);
    }

    private bool IsFinancialEnvironmentAllowed(string? mode) =>
        PaymentModePolicy.IsFinancialEnvironmentAllowed(_configuration, _db, mode, _environment);

    // Read-only confirmation: the shared allocator remains the financial writer.
    private async Task<bool> HasConfirmedAllocationAsync(
        HospitalPaymentRecoveryAttempt attempt, CancellationToken ct)
    {
        if (attempt.PaymentSource != "Order" || attempt.HospitalPaymentOrderId is not > 0 ||
            attempt.HospitalPaymentQrId.HasValue) return false;
        var order = await _db.HospitalPaymentOrders.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == attempt.HospitalPaymentOrderId && x.HospitalId == attempt.HospitalId, ct);
        if (order == null || !IsFinancialEnvironmentAllowed(order.Mode) ||
            order.Status != "Captured" || order.CashfreeCredentialId is not > 0 ||
            order.GatewayPaymentId != attempt.GatewayPaymentId ||
            string.IsNullOrWhiteSpace(order.GatewayOrderId) || order.Amount <= 0m ||
            order.Currency != "INR") return false;
        var credential = await _db.CashfreeMerchantCredentials.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == order.CashfreeCredentialId.Value, ct);
        if (credential == null || !credential.IsVerified || !credential.HasStoredCredentials() ||
            !credential.MatchesHistoricalPayment(CashfreeMerchantCredential.MerchantTypeHospital,
                attempt.HospitalId, order.Mode)) return false;
        var captures = await _db.HospitalPaymentTransactions.AsNoTracking().Where(x =>
            x.GatewayPaymentId == attempt.GatewayPaymentId).Take(2).ToListAsync(ct);
        if (captures.Count != 1) return false;
        var capture = captures[0];
        if (capture.HospitalId != attempt.HospitalId || capture.HospitalPaymentOrderId != order.Id ||
            capture.HospitalPaymentQrId.HasValue || capture.PaymentSource != "Order" ||
            capture.Status != "Captured" || capture.Mode != order.Mode || capture.Amount != order.Amount ||
            capture.BillingId != order.BillingId || capture.GatewayOrderId != order.GatewayOrderId)
            return false;
        var ledgers = await _db.BillingPaymentTransactions.AsNoTracking().Where(x =>
            x.PaymentMethod == "Cashfree" && x.ReferenceNumber == attempt.GatewayPaymentId)
            .Take(2).ToListAsync(ct);
        if (ledgers.Count != 1) return false;
        var ledger = ledgers[0];
        return ledger.Id == capture.BillingPaymentTransactionId && ledger.HospitalId == attempt.HospitalId &&
               ledger.BillingId == order.BillingId && ledger.BranchId == order.BranchId &&
               ledger.Amount == order.Amount && ledger.Status == "Paid";
    }

    /// <summary>
    /// Marks stale Processing attempts as ManualReview.
    /// No payment allocation or Cashfree calls are performed.
    /// </summary>
    public async Task<int> MarkStaleAttemptsForReviewAsync(
        int minimumAgeMinutes = 30,
        CancellationToken cancellationToken = default)
    {
        if (minimumAgeMinutes < 5)
        {
            throw new ArgumentOutOfRangeException(
                nameof(minimumAgeMinutes),
                "Minimum age must be at least five minutes.");
        }

        var now = DateTime.UtcNow;
        var cutoff = now.AddMinutes(-minimumAgeMinutes);

        var updated = await _db.HospitalPaymentRecoveryAttempts
            .Where(x =>
                x.Status == "Processing" &&
                x.StartedAtUtc <= cutoff)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                        x => x.Status,
                        "ManualReview")
                    .SetProperty(
                        x => x.ErrorMessage,
                        "Recovery attempt timed out. " +
                        "Verify Cashfree status and invoice " +
                        "allocation before taking further action.")
                    .SetProperty(
                        x => x.CompletedAtUtc,
                        (DateTime?)now)
                    .SetProperty(
                        x => x.NextRetryAtUtc,
                        (DateTime?)null),
                cancellationToken);

        if (updated > 0)
        {
            _logger.LogWarning(
                "{Count} stale recovery attempts " +
                "marked for manual review.",
                updated);
        }

        return updated;
    }
}
