using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Data;
using AuthDemo.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace AuthDemo.Services;

/// <summary>
/// Discovers unresolved hospital Cashfree payments and, only when explicitly enabled,
/// invokes the verified payment recovery executor in small sequential batches.
/// No new payments or refunds are created by this worker.
/// Discovers successful order payments, including order-backed dynamic QR.
/// Discovers hosted Cashfree links in a separate bounded batch.
/// Legacy standalone QR records are not automatically allocated.
/// </summary>
public sealed class HospitalReconciliationDiscoveryWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly ILogger<HospitalReconciliationDiscoveryWorker> _logger;
    private readonly IHostEnvironment? _environment;

    private sealed record Candidate(int HospitalId, string Source, long SourceId,
        string PaymentId, DateTime CreatedAtUtc, string Mode);

    private long _discoveryCursor;
    private long _terminationDiscoveryCursor;
    private long _linkDiscoveryCursor;
    private readonly SemaphoreSlim _nonMySqlLease = new(1, 1);

    public HospitalReconciliationDiscoveryWorker(
        IServiceScopeFactory scopes,
        IConfiguration config,
        ILogger<HospitalReconciliationDiscoveryWorker> logger,
        IHostEnvironment? environment = null)
    {
        _scopes = scopes;
        _config = config;
        _logger = logger;
        _environment = environment;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_config.GetValue<bool>("HospitalReconciliationWorker:Enabled"))
        {
            _logger.LogInformation("Hospital reconciliation worker is disabled.");
            return;
        }

        var intervalMinutes = Math.Clamp(
            _config.GetValue("HospitalReconciliationWorker:IntervalMinutes", 30), 5, 1440);
        var automatic = _config.GetValue<bool>(
            "HospitalPaymentRecovery:AutomaticAllocationEnabled");
        var cancellationRecovery = _config.GetValue<bool>(
            "HospitalReconciliationWorker:CancellationRecoveryEnabled");

        _logger.LogWarning(
            "Hospital reconciliation worker started. AutomaticAllocationEnabled={Automatic}, CancellationRecoveryEnabled={CancellationRecovery}",
            automatic, cancellationRecovery);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(intervalMinutes));
        try
        {
            do
            {
                try
                {
                    await RunIterationAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Hospital reconciliation iteration failed.");
                }
            }
            while (_config.GetValue<bool>("HospitalReconciliationWorker:Enabled") &&
                await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    private bool IsModeAllowed(AppDbContext db, string? mode) =>
        PaymentModePolicy.IsFinancialEnvironmentAllowed(_config, db, mode, _environment);

    private string[] AllowedModes(AppDbContext db)
    {
        var modes = new List<string>(2);
        if (IsModeAllowed(db, PaymentModePolicy.TestMode)) modes.Add(PaymentModePolicy.TestMode);
        if (IsModeAllowed(db, PaymentModePolicy.LiveMode)) modes.Add(PaymentModePolicy.LiveMode);
        return modes.ToArray();
    }

    private static string? ReadId(JsonElement source, string name)
    {
        if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty(name, out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    private static bool HasAmount(JsonElement source, string name, decimal expected) =>
        source.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDecimal(out var amount) && amount == expected;

    // Separate opt-in for hosted links; discovery never creates a new payment.
    private bool LinkAllocationEnabled() =>
        _config.GetValue<bool>("HospitalReconciliationWorker:Enabled") &&
        _config.GetValue<bool>("HospitalPaymentRecovery:AutomaticAllocationEnabled") &&
        _config.GetValue<bool>("HospitalReconciliationWorker:PaymentLinkRecoveryEnabled");

    private async Task DiscoverLinksAsync(AppDbContext db, DateTime cutoff,
        int limit, string[] allowedModes, CancellationToken ct)
    {
        if (!_config.GetValue<bool>("HospitalReconciliationWorker:PaymentLinkRecoveryEnabled"))
            return;

        var eligible = db.HospitalPaymentLinks.AsNoTracking().Where(x =>
            x.CreatedAtUtc <= cutoff && x.HospitalId > 0 &&
            x.Provider == "Cashfree" && x.CashfreeCredentialId > 0 &&
            x.GatewayLinkId != null && x.GatewayLinkId != "" &&
            x.Amount > 0m && x.Currency == "INR" &&
            allowedModes.Contains(x.Mode) &&
            !x.RequiresManualReview &&
            (x.Status == "Creating" || x.Status == "Active" ||
             x.Status == "Expired" || x.Status == "Failed"));

        var links = await eligible.Where(x => x.Id > _linkDiscoveryCursor)
            .OrderBy(x => x.Id).Take(limit).ToListAsync(ct);
        if (links.Count == 0)
        {
            _linkDiscoveryCursor = 0;
            links = await eligible.OrderBy(x => x.Id).Take(limit).ToListAsync(ct);
        }

        foreach (var link in links)
        {
            ct.ThrowIfCancellationRequested();
            if (!_config.GetValue<bool>("HospitalReconciliationWorker:Enabled") ||
                !_config.GetValue<bool>("HospitalReconciliationWorker:PaymentLinkRecoveryEnabled")) break;
            _linkDiscoveryCursor = link.Id;
            if (!IsModeAllowed(db, link.Mode)) break;
            try
            {
                await using var itemScope = _scopes.CreateAsyncScope();
                var gateway = itemScope.ServiceProvider.GetRequiredService<HospitalCashfreeGatewayService>();
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lookup.CancelAfter(TimeSpan.FromSeconds(45));
                var verified = await gateway.VerifyPaymentLinkPaymentAsync(link.HospitalId,
                    link.Mode!, link.GatewayLinkId!, link.Amount!.Value,
                    link.CashfreeCredentialId!.Value, lookup.Token);
                if (verified == null)
                {
                    if (link.ExpiresAtUtc <= DateTime.UtcNow && LinkAllocationEnabled() && IsModeAllowed(db, link.Mode))
                    {
                        var expiryService = itemScope.ServiceProvider.GetRequiredService<HospitalPaymentLinkService>();
                        using var expiryTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        expiryTimeout.CancelAfter(TimeSpan.FromMinutes(2));
                        await expiryService.ReconcileAsync(link.HospitalId, link.Id, expiryTimeout.Token);
                    }
                    continue;
                }
                if (verified.Amount != link.Amount || verified.Currency != "INR" ||
                    string.IsNullOrWhiteSpace(verified.GatewayPaymentId) ||
                    string.IsNullOrWhiteSpace(verified.GatewayOrderId) ||
                    (link.GatewayPaymentId != null && link.GatewayPaymentId != verified.GatewayPaymentId) ||
                    (link.GatewayOrderId != null && link.GatewayOrderId != verified.GatewayOrderId))
                {
                    _logger.LogWarning("Hosted link payment identity mismatch. LinkId={LinkId}", link.Id);
                    continue;
                }
                if (await db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x => x.Id != link.Id &&
                    (x.GatewayPaymentId == verified.GatewayPaymentId || x.GatewayOrderId == verified.GatewayOrderId), ct) ||
                    await db.HospitalPaymentQrs.AsNoTracking().AnyAsync(x => x.GatewayPaymentId == verified.GatewayPaymentId, ct) ||
                    await db.HospitalPaymentOrders.AsNoTracking().AnyAsync(x =>
                        (x.GatewayPaymentId == verified.GatewayPaymentId || x.GatewayOrderId == verified.GatewayOrderId) &&
                        (!link.HospitalPaymentOrderId.HasValue || x.Id != link.HospitalPaymentOrderId.Value), ct))
                {
                    _logger.LogWarning("Conflicting hosted link payment mapping. LinkId={LinkId}", link.Id);
                    continue;
                }
                if (!LinkAllocationEnabled() || !IsModeAllowed(db, link.Mode))
                {
                    _logger.LogInformation("Verified hosted link found in discovery-only mode. LinkId={LinkId}", link.Id);
                    continue;
                }
                // The link service re-verifies and owns mapping, allocation and finalization.
                // Never create or cancel a hosted link from recovery.
                var service = itemScope.ServiceProvider.GetRequiredService<HospitalPaymentLinkService>();
                using var recoveryTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                recoveryTimeout.CancelAfter(TimeSpan.FromMinutes(2));
                var result = await service.ReconcileAsync(link.HospitalId, link.Id, recoveryTimeout.Token);
                var statusCode = result is ObjectResult obj ? obj.StatusCode ?? 200 :
                    result is StatusCodeResult status ? status.StatusCode : 500;
                // HTTP status alone is not proof of allocation; read persisted final state.
                var confirmed = await db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x =>
                    x.Id == link.Id && x.HospitalId == link.HospitalId && x.Status == "Paid" &&
                    x.Mode == link.Mode && x.CashfreeCredentialId == link.CashfreeCredentialId &&
                    x.GatewayPaymentId == verified.GatewayPaymentId && x.PaidAmount == link.Amount &&
                    x.HospitalPaymentTransactionId > 0 && x.PaidAtUtc != null, ct);
                _logger.LogInformation("Hosted link recovery checked. HospitalId={HospitalId}, LinkId={LinkId}, HttpStatus={HttpStatus}, LocalPaidState={LocalPaidState}",
                    link.HospitalId, link.Id, statusCode, confirmed);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Hosted link recovery incomplete. HospitalId={HospitalId}, LinkId={LinkId}", link.HospitalId, link.Id);
            }
        }
    }

    private bool CancellationRecoveryEnabled() =>
        _config.GetValue<bool>("HospitalReconciliationWorker:Enabled") &&
        _config.GetValue<bool>("HospitalReconciliationWorker:CancellationRecoveryEnabled");

    private async Task<(HashSet<long> HandledIds, List<Candidate> PaidCandidates)> DiscoverTerminationRequestsAsync(
        AppDbContext db,
        DateTime cutoff,
        int limit,
        string[] allowedModes,
        MySqlConnection? lockConnection,
        CancellationToken ct)
    {
        var handledIds = new HashSet<long>();
        var paidCandidates = new List<Candidate>();
        if (!CancellationRecoveryEnabled())
            return (handledIds, paidCandidates);

        var eligible = db.HospitalPaymentOrders.AsNoTracking()
            .Where(x => x.CreatedAt <= cutoff && x.CashfreeCredentialId > 0 &&
                x.GatewayOrderId != null && x.GatewayOrderId != "" &&
                x.Currency == "INR" && x.Amount > 0m &&
                !db.HospitalPaymentLinks.Any(link => link.HospitalPaymentOrderId == x.Id) &&
                allowedModes.Contains(x.Mode) &&
                x.Status == "TerminationRequested");

        var orders = await eligible.Where(x => x.Id > _terminationDiscoveryCursor)
            .OrderBy(x => x.Id).Take(limit).ToListAsync(ct);
        if (orders.Count == 0)
        {
            _terminationDiscoveryCursor = 0;
            orders = await eligible.OrderBy(x => x.Id).Take(limit).ToListAsync(ct);
        }

        if (orders.Count == 0)
            return (handledIds, paidCandidates);

        var statsByGroup = new Dictionary<(int HospitalId, string Mode), (int Checked, int Cancelled, int Pending, int Paid, int Retained)>();

        foreach (var order in orders)
        {
            ct.ThrowIfCancellationRequested();
            if (!CancellationRecoveryEnabled()) break;
            if (lockConnection != null && lockConnection.State != ConnectionState.Open)
            {
                _logger.LogWarning("Reconciliation discovery lease connection dropped during termination recovery; stopping batch.");
                break;
            }
            _terminationDiscoveryCursor = order.Id;
            if (!IsModeAllowed(db, order.Mode)) break;

            var key = (order.HospitalId, order.Mode);
            statsByGroup.TryGetValue(key, out var counts);
            counts.Checked++;

            try
            {
                await using var itemScope = _scopes.CreateAsyncScope();
                var orderService = itemScope.ServiceProvider.GetRequiredService<HospitalPaymentOrderService>();
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lookup.CancelAfter(TimeSpan.FromSeconds(45));

                var result = await orderService.RecoverTerminationPendingOrderAsync(
                    order.HospitalId, order.Id, lookup.Token);

                handledIds.Add(order.Id);

                if (result.Outcome == "Cancelled" || result.Outcome == "AlreadyCancelled")
                {
                    counts.Cancelled++;
                    _logger.LogInformation(
                        "Background cancellation recovery finalized order. HospitalId={HospitalId}, OrderId={OrderId}, LocalOrderId={LocalOrderId}, Outcome={Outcome}, GatewayOrderStatus={GatewayOrderStatus}, ReservationReleased={ReservationReleased}",
                        order.HospitalId, order.Id, order.LocalOrderId, result.Outcome, result.GatewayOrderStatus, result.ReservationReleased);
                }
                else if (result.Outcome == "StillTerminationPending")
                {
                    counts.Pending++;
                    _logger.LogInformation(
                        "Background cancellation recovery retained TerminationRequested order. HospitalId={HospitalId}, OrderId={OrderId}, LocalOrderId={LocalOrderId}, GatewayOrderStatus={GatewayOrderStatus}",
                        order.HospitalId, order.Id, order.LocalOrderId, result.GatewayOrderStatus);
                }
                else if (result.Outcome == "PaidNeedsAllocation")
                {
                    counts.Paid++;
                    var paymentId = result.SuccessfulPaymentId;
                    if (!string.IsNullOrWhiteSpace(paymentId) &&
                        paymentId.Length <= 150 &&
                        paymentId == paymentId.Trim() &&
                        !paymentId.Any(char.IsControl) &&
                        (string.IsNullOrWhiteSpace(order.GatewayPaymentId) || order.GatewayPaymentId == paymentId))
                    {
                        var nowForRetry = DateTime.UtcNow;
                        var latest = await db.HospitalPaymentRecoveryAttempts.AsNoTracking()
                            .Where(a => a.HospitalId == order.HospitalId && a.GatewayPaymentId == paymentId)
                            .OrderByDescending(a => a.AttemptNumber).FirstOrDefaultAsync(ct);
                        if (latest == null || (latest.Status == "Failed" &&
                            latest.NextRetryAtUtc != null && latest.NextRetryAtUtc <= nowForRetry))
                        {
                            paidCandidates.Add(new Candidate(
                                order.HospitalId, "Order", order.Id, paymentId, order.CreatedAt, order.Mode));
                        }
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Paid TerminationRequested order missing verified payment ID. HospitalId={HospitalId}, OrderId={OrderId}",
                            order.HospitalId, order.Id);
                    }
                }
                else
                {
                    counts.Retained++;
                    _logger.LogWarning(
                        "Background cancellation recovery retained reservation for unresolved order. HospitalId={HospitalId}, OrderId={OrderId}, Outcome={Outcome}, GatewayOrderStatus={GatewayOrderStatus}, GatewayPaymentStatus={GatewayPaymentStatus}",
                        order.HospitalId, order.Id, result.Outcome, result.GatewayOrderStatus ?? "NONE", result.GatewayPaymentStatus ?? "NONE");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                counts.Retained++;
                _logger.LogWarning(ex,
                    "Background cancellation recovery lookup incomplete; reservation retained. HospitalId={HospitalId}, LocalOrder={OrderId}",
                    order.HospitalId, order.Id);
            }

            statsByGroup[key] = counts;
        }

        if (statsByGroup.Count > 0)
        {
            var now = DateTime.UtcNow;
            foreach (var group in statsByGroup)
            {
                db.AuditLogs.Add(new AuditLog
                {
                    UserId = 0,
                    UserName = "System",
                    Role = "System",
                    ClinicId = group.Key.HospitalId,
                    Action = "HospitalCancellationRecovery",
                    Timestamp = now,
                    LoginTime = now,
                    SystemAction = $"Mode={group.Key.Mode}; checked={group.Value.Checked}; " +
                        $"cancelled={group.Value.Cancelled}; stillPending={group.Value.Pending}; " +
                        $"paidCandidates={group.Value.Paid}; retained={group.Value.Retained}"
                });
            }
            await db.SaveChangesAsync(ct);
        }

        return (handledIds, paidCandidates);
    }

    private const string LockResource = "Adminclinic:HospitalReconciliationDiscovery:v1";

    public async Task RunIterationAsync(CancellationToken ct = default)
    {
        await using var scope = _scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var isMySql = db.Database.IsMySql();
        MySqlConnection? lockConnection = null;
        var acquired = false;
        try
        {
            if (isMySql)
            {
                var connectionString = db.Database.GetConnectionString();
                if (string.IsNullOrWhiteSpace(connectionString))
                    throw new InvalidOperationException("MySQL connection string is missing.");

                // A MySQL session-scoped advisory lock on a dedicated connection prevents
                // overlapping worker iterations across application instances.
                lockConnection = new MySqlConnection(connectionString);
                await lockConnection.OpenAsync(ct);
                acquired = await MySqlAdvisoryLockHelper.TryAcquireAsync(
                    lockConnection, LockResource, timeoutSeconds: 0, cancellationToken: ct);
            }
            else if (string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal))
            {
                acquired = await _nonMySqlLease.WaitAsync(0, ct);
            }
            else
            {
                throw new InvalidOperationException("Unsupported database provider for reconciliation advisory locking.");
            }

            if (!acquired)
            {
                _logger.LogInformation("Another reconciliation worker holds the lease.");
                return;
            }

            if (!_config.GetValue<bool>("HospitalReconciliationWorker:Enabled")) return;

            var allowedModes = AllowedModes(db);
            if (allowedModes.Length == 0)
            {
                _logger.LogWarning("Hospital reconciliation skipped: sandbox database configuration is incomplete or mismatched.");
                return;
            }

            var minimumAge = Math.Clamp(
                _config.GetValue("HospitalReconciliationWorker:MinimumAgeMinutes", 15),
                1, 1440);
            var cancellationMinimumAge = Math.Clamp(
                _config.GetValue("HospitalReconciliationWorker:CancellationMinimumAgeMinutes", 2),
                0, 1440);
            var cutoff = DateTime.UtcNow.AddMinutes(-minimumAge);
            var cancellationCutoff = DateTime.UtcNow.AddMinutes(-cancellationMinimumAge);
            var limit = Math.Clamp(
                _config.GetValue("HospitalReconciliationWorker:BatchSize", 10), 1, 25);

            var (handledTerminationIds, terminationPaidCandidates) =
                await DiscoverTerminationRequestsAsync(
                    db, cancellationCutoff, limit, allowedModes, lockConnection, ct);

            await DiscoverLinksAsync(db, cutoff, limit, allowedModes, ct);

            var eligible = db.HospitalPaymentOrders.AsNoTracking()
                .Where(x => x.CreatedAt <= cutoff && x.CashfreeCredentialId > 0 &&
                    x.GatewayOrderId != null && x.GatewayOrderId != "" &&
                    x.Currency == "INR" && x.Amount > 0m &&
                    !db.HospitalPaymentLinks.Any(link => link.HospitalPaymentOrderId == x.Id) &&
                    allowedModes.Contains(x.Mode) &&
                    (x.Status == "Creating" || x.Status == "Pending" ||
                     x.Status == "QrInitiating" || x.Status == "QrIssued" ||
                     x.Status == "Expired" || x.Status == "Failed" ||
                     x.Status == "TerminationRequested"));

            var orders = await eligible.Where(x => x.Id > _discoveryCursor)
                .OrderBy(x => x.Id).Take(limit).ToListAsync(ct);
            if (orders.Count == 0)
            {
                _discoveryCursor = 0;
                orders = await eligible.OrderBy(x => x.Id).Take(limit).ToListAsync(ct);
            }

            var selected = new List<Candidate>(terminationPaidCandidates);
            foreach (var order in orders)
            {
                ct.ThrowIfCancellationRequested();
                if (!_config.GetValue<bool>("HospitalReconciliationWorker:Enabled")) break;
                _discoveryCursor = order.Id;
                if (handledTerminationIds.Contains(order.Id)) continue;
                if (!IsModeAllowed(db, order.Mode)) break;
                try
                {
                    await using var gatewayScope = _scopes.CreateAsyncScope();
                    var gateway = gatewayScope.ServiceProvider
                        .GetRequiredService<HospitalCashfreeGatewayService>();
                    using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    lookup.CancelAfter(TimeSpan.FromSeconds(45));
                    var remoteOrder = await gateway.FetchOrderAsync(order.HospitalId,
                        order.Mode, order.GatewayOrderId!, order.CashfreeCredentialId!.Value,
                        lookup.Token, order.CfOrderId);
                    var remoteOrderStatus = ReadId(remoteOrder, "order_status")?.Trim().ToUpperInvariant();

                    // Separate cancellation reconciliation branch before the PAID-only filter so
                    // TerminationRequested orders are recovered without starvation or manual PATCHes.
                    if (order.Status == "TerminationRequested" && remoteOrderStatus != "PAID")
                    {
                        if (CancellationRecoveryEnabled() &&
                            (lockConnection == null || lockConnection.State == ConnectionState.Open))
                        {
                            var orderService = gatewayScope.ServiceProvider
                                .GetRequiredService<HospitalPaymentOrderService>();
                            var cancellationResult = await orderService.RecoverTerminationPendingOrderAsync(
                                order.HospitalId, order.Id, lookup.Token);
                            _logger.LogInformation(
                                "Discovery cancellation branch processed. HospitalId={HospitalId}, OrderId={OrderId}, Outcome={Outcome}, RemoteStatus={RemoteStatus}, ReservationReleased={ReservationReleased}",
                                order.HospitalId, order.Id, cancellationResult.Outcome, remoteOrderStatus ?? "UNKNOWN", cancellationResult.ReservationReleased);
                        }
                        continue;
                    }

                    if (remoteOrderStatus != "PAID") continue;
                    if (ReadId(remoteOrder, "order_id") != order.GatewayOrderId ||
                        ReadId(remoteOrder, "order_currency") != "INR" ||
                        !HasAmount(remoteOrder, "order_amount", order.Amount))
                    {
                        _logger.LogWarning("Paid gateway order amount/currency mismatch. LocalOrder={OrderId}", order.Id);
                        continue;
                    }
                    var payments = await gateway.FetchOrderPaymentsAsync(order.HospitalId,
                        order.Mode, order.GatewayOrderId!, order.CashfreeCredentialId.Value,
                        lookup.Token);
                    if (payments.ValueKind != JsonValueKind.Array) continue;
                    var successful = payments.EnumerateArray()
                        .Where(p => ReadId(p, "payment_status") == "SUCCESS").ToArray();
                    if (successful.Length != 1)
                    {
                        _logger.LogWarning("Paid order has missing or ambiguous successful payments. LocalOrder={OrderId}", order.Id);
                        continue;
                    }
                    var payment = successful[0];
                    var paymentId = ReadId(payment, "cf_payment_id");
                    if (string.IsNullOrWhiteSpace(paymentId) || paymentId.Length > 150 ||
                        paymentId != paymentId.Trim() || paymentId.Any(char.IsControl) ||
                        ReadId(payment, "order_id") != order.GatewayOrderId ||
                        ReadId(payment, "payment_currency") != "INR" ||
                        !HasAmount(payment, "payment_amount", order.Amount) ||
                        (!string.IsNullOrWhiteSpace(order.GatewayPaymentId) &&
                         order.GatewayPaymentId != paymentId))
                    {
                        _logger.LogWarning("Successful payment identity conflicts with local order. LocalOrder={OrderId}", order.Id);
                        continue;
                    }

                    var nowForRetry = DateTime.UtcNow;
                    var latest = await db.HospitalPaymentRecoveryAttempts.AsNoTracking()
                        .Where(a => a.HospitalId == order.HospitalId && a.GatewayPaymentId == paymentId)
                        .OrderByDescending(a => a.AttemptNumber).FirstOrDefaultAsync(ct);
                    if (latest != null && (latest.Status != "Failed" ||
                        latest.NextRetryAtUtc == null || latest.NextRetryAtUtc > nowForRetry))
                        continue;

                    // Do not persist an unallocated payment ID here. The executor
                    // verifies the original order and the allocator owns financial writes.
                    selected.Add(new Candidate(order.HospitalId, "Order", order.Id,
                        paymentId, order.CreatedAt, order.Mode));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Cashfree discovery lookup failed. Hospital={HospitalId}, LocalOrder={OrderId}",
                        order.HospitalId, order.Id);
                }
            }

            // The same gateway payment ID in multiple sources is ambiguous.
            // Never guess which invoice to credit.
            var duplicates = selected.GroupBy(x => x.PaymentId, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

            // Check for conflicting mappings even outside the selected batch.
            foreach (var candidate in selected)
            {
                if (await db.HospitalPaymentOrders.AsNoTracking().AnyAsync(x =>
                    x.Id != candidate.SourceId && x.GatewayPaymentId == candidate.PaymentId, ct) ||
                    await db.HospitalPaymentQrs.AsNoTracking().AnyAsync(x =>
                        x.GatewayPaymentId == candidate.PaymentId, ct) ||
                    await db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x =>
                        x.GatewayPaymentId == candidate.PaymentId, ct))
                    duplicates.Add(candidate.PaymentId);
            }

            var automatic = _config.GetValue<bool>(
                "HospitalPaymentRecovery:AutomaticAllocationEnabled");
            var now = DateTime.UtcNow;
            foreach (var group in selected.GroupBy(x => new { x.HospitalId, x.Mode }))
            {
                db.AuditLogs.Add(new AuditLog
                {
                    UserId = 0,
                    UserName = "System",
                    Role = "System",
                    ClinicId = group.Key.HospitalId,
                    Action = "HospitalReconciliationDiscovery",
                    Timestamp = now,
                    LoginTime = now,
                    SystemAction = $"Candidates={group.Count()}; " +
                        $"orderCandidates={group.Count(x => x.Source == "Order")}; " +
                        $"qrCandidates={group.Count(x => x.Source == "Qr")}; " +
                        $"minimumAgeMinutes={minimumAge}; " +
                        $"mode={group.Key.Mode}; automaticAllocationEnabled={automatic}; " +
                        $"ambiguousPaymentIds={group.Count(x => duplicates.Contains(x.PaymentId))}"
                });
            }
            if (selected.Count > 0)
                await db.SaveChangesAsync(ct);

            if (automatic)
            {
                // A separate DI scope per payment avoids sharing one DbContext
                // across gateway calls or recovering from an EF failure.
                foreach (var candidate in selected)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!_config.GetValue<bool>("HospitalReconciliationWorker:Enabled") ||
                        !_config.GetValue<bool>("HospitalPaymentRecovery:AutomaticAllocationEnabled")) break;
                    if (!IsModeAllowed(db, candidate.Mode)) break;
                    if (duplicates.Contains(candidate.PaymentId))
                    {
                        _logger.LogError(
                            "Ambiguous gateway payment ID in discovered sources. Hospital={HospitalId}",
                            candidate.HospitalId);
                        continue;
                    }

                    if (lockConnection != null && lockConnection.State != ConnectionState.Open)
                    {
                        _logger.LogWarning("Reconciliation discovery lease connection dropped; stopping batch.");
                        break;
                    }
                    try
                    {
                        await using var itemScope = _scopes.CreateAsyncScope();
                        var executor = itemScope.ServiceProvider
                            .GetRequiredService<HospitalPaymentRecoveryExecutor>();
                        var result = await executor.ExecuteAsync(
                            candidate.HospitalId,
                            candidate.Source,
                            candidate.PaymentId,
                            orderId: candidate.SourceId,
                            qrId: null,
                            cancellationToken: ct);

                        _logger.LogInformation(
                            "Recovery candidate processed. Hospital={HospitalId}, Source={Source}, Status={Status}",
                            candidate.HospitalId, candidate.Source, result.Status);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex,
                            "Recovery candidate failed. Hospital={HospitalId}, Source={Source}",
                            candidate.HospitalId, candidate.Source);
                    }
                }
            }
            else
            {
                _logger.LogInformation(
                    "Read-only reconciliation discovery found {Count} candidates.",
                    selected.Count);
            }
        }
        finally
        {
            if (lockConnection != null)
            {
                if (acquired)
                {
                    try
                    {
                        if (lockConnection.State != ConnectionState.Open ||
                            !await MySqlAdvisoryLockHelper.TryReleaseAsync(lockConnection, LockResource))
                        {
                            _logger.LogWarning("Reconciliation discovery lock release incomplete; clearing pool.");
                            await MySqlAdvisoryLockHelper.ClearPoolIfMySqlAsync(lockConnection);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to release reconciliation session lease.");
                        await MySqlAdvisoryLockHelper.ClearPoolIfMySqlAsync(lockConnection);
                    }
                }
                await lockConnection.DisposeAsync();
            }
            else if (acquired)
            {
                _nonMySqlLease.Release();
            }
        }

        // Separate from discovery lease; stale attempts always require review.
        await using var staleScope = _scopes.CreateAsyncScope();
        var staleDb = staleScope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (AllowedModes(staleDb).Length == 0 || !_config.GetValue<bool>("HospitalReconciliationWorker:Enabled")) return;
        var recovery = staleScope.ServiceProvider
            .GetRequiredService<HospitalPaymentRecoveryService>();
        var staleMinutes = Math.Clamp(
            _config.GetValue("HospitalReconciliationWorker:StaleRecoveryMinutes", 30),
            5, 1440);
        var stale = await recovery.MarkStaleAttemptsForReviewAsync(staleMinutes, ct);
        if (stale > 0)
            _logger.LogWarning("Marked {Count} stale recovery attempts for manual review.", stale);
    }
}
