using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Data;
using System.Security.Claims;
using System.Text.Json;
using AuthDemo.Authorization;
using AuthDemo.Data;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AuthDemo.Controllers;



[ApiController]
[Route("api/hospital-payments")]
[Authorize(Roles = "Receptionist,Admin,Pharmacist")]
[RequirePermission("Billing")]
public sealed class HospitalPaymentsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly HospitalCashfreeGatewayService _gateway;
    private readonly HospitalPaymentOrderService _orderService;
    private readonly HospitalPaymentAllocationService _allocationService;
    private readonly ILogger<HospitalPaymentsController> _logger;

    public HospitalPaymentsController(
        AppDbContext db,
        HospitalCashfreeGatewayService gateway,
        HospitalPaymentOrderService orderService,
        HospitalPaymentAllocationService allocationService,
        ILogger<HospitalPaymentsController> logger)
    {
        _db = db;
        _gateway = gateway;
        _orderService = orderService;
        _allocationService = allocationService;
        _logger = logger;
    }

    private int HospitalId =>
        int.TryParse(User.FindFirstValue("HospitalId"), out var id) ? id : 0;

    private int? BranchId =>
        int.TryParse(User.FindFirstValue("BranchId"), out var id) ? id : null;

    private bool BranchAllowed(int? billBranch) =>
        User.IsInRole("Admin") || (BranchId.HasValue && BranchId.Value > 0 && BranchId == billBranch);

    private bool CanAccessBill(Billing bill) =>
        HospitalId > 0 && bill.HospitalId == HospitalId && BranchAllowed(bill.BranchId)
        && (!User.IsInRole("Pharmacist")
            || string.Equals(bill.BillingType, "Pharmacy", StringComparison.OrdinalIgnoreCase));

    private void AddHospitalPaymentAudit(string action, string detail)
    {
        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return;

        _db.AuditLogs.Add(new AuditLog
        {
            UserId = userId,
            UserName = User.FindFirstValue(ClaimTypes.Name)
                ?? User.Identity?.Name
                ?? "Admin",
            Role = "Admin",
            ClinicId = HospitalId,
            Action = action,
            SystemAction = detail,
            IsLoginActivity = false,
            IpAddress = HttpContext.Connection.RemoteIpAddress?.ToString(),
            Browser = Request.Headers.UserAgent.ToString(),
            Timestamp = DateTime.UtcNow,
            LoginTime = DateTime.UtcNow
        });
    }

    private async Task TryPersistHospitalPaymentAuditAsync(string action, string detail, CancellationToken ct)
    {
        try
        {
            AddHospitalPaymentAudit(action, detail);
            if (_db.ChangeTracker.HasChanges())
                await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex,
                "Failed to persist hospital payment audit log. HospitalId={HospitalId}, Action={Action}",
                HospitalId, action);
            _db.ChangeTracker.Clear();
        }
    }

    private static string? Value(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object || !obj.TryGetProperty(name, out var v)) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() :
            v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null;
    }

    private IQueryable<HospitalPaymentOrder> Candidates() =>
        _db.HospitalPaymentOrders.AsNoTracking().Where(x => x.HospitalId == HospitalId
            && x.CashfreeCredentialId > 0 && x.GatewayOrderId != null && x.GatewayOrderId != ""
            && !_db.HospitalPaymentLinks.Any(l => l.HospitalPaymentOrderId == x.Id)
            && (x.Status == "Creating" || x.Status == "Pending" || x.Status == "QrInitiating"
                || x.Status == "QrIssued" || x.Status == "Expired" || x.Status == "Failed"
                || x.Status == "TerminationRequested"));

    [HttpGet("reconciliation/candidates")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetReconciliationCandidates(int limit = 50)
    {
        if (HospitalId <= 0) return Forbid();
        if (limit is < 1 or > 100) return BadRequest();
        var candidates = await Candidates().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(limit)
            .Select(x => new { x.Id, x.BillingId, x.GatewayPaymentId, x.Amount, x.Mode, x.Status, x.LocalOrderId, x.CreatedAt }).ToListAsync();
        return Ok(new { total = candidates.Count, candidates });
    }

    [HttpGet("reconciliation/summary")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetReconciliationSummary(int minimumAgeMinutes = 10)
    {
        if (HospitalId <= 0) return Forbid();
        if (minimumAgeMinutes is < 1 or > 1440) return BadRequest();
        var cutoff = DateTime.UtcNow.AddMinutes(-minimumAgeMinutes);
        var count = await Candidates().CountAsync(x => x.CreatedAt <= cutoff);
        return Ok(new { hospitalId = HospitalId, localOrderCandidates = count, totalLocalCandidates = count });
    }

    [HttpPost("reconciliation/discovered-batch")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ReconcileDiscoveredCandidates(int limit = 10, int minimumAgeMinutes = 10, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        if (HospitalId <= 0) return Forbid();
        if (limit is < 1 or > 25 || minimumAgeMinutes is < 1 or > 1440) return BadRequest();
        var cutoff = DateTime.UtcNow.AddMinutes(-minimumAgeMinutes);
        var orders = await Candidates().Where(x => x.CreatedAt <= cutoff).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Take(limit).ToListAsync(cancellationToken);
        if (dryRun) return Ok(new { dryRun, candidates = orders.Select(x => new { x.Id, x.BillingId, x.Status }) });
        var results = new List<object>();
        foreach (var order in orders)
        {
            var result = await VerifyOrderAsync(order, null, cancellationToken);
            results.Add(new { order.Id, outcome = (result as ObjectResult)?.Value });
        }
        AddHospitalPaymentAudit("HospitalPaymentReconciliationBatch", $"Checked={results.Count}");
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(new { total = results.Count, results });
    }
    // Hospital-scoped reconciliation audit history. This reads existing AuditLogs;
    // no new table or migration is required. It contains batch summaries only,
    // never gateway secrets or patient information.
    [HttpGet("reconciliation/history")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetReconciliationHistory(
        [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        if (HospitalId <= 0) return Forbid();
        if (limit is < 1 or > 100)
            return BadRequest(new { message = "Limit must be between 1 and 100." });

        var history = await _db.AuditLogs.AsNoTracking()
            .Where(x => x.ClinicId == HospitalId
                && x.Action == "HospitalPaymentReconciliationBatch")
            .OrderByDescending(x => x.Timestamp)
            .ThenByDescending(x => x.Id)
            .Take(limit)
            .Select(x => new {
                x.Id,
                x.Timestamp,
                x.UserId,
                x.UserName,
                summary = x.SystemAction
            })
            .ToListAsync(cancellationToken);

        return Ok(new
        {
            total = history.Count,
            history,
            note = "Completed batch-run summaries only. This is not a gateway transaction ledger."
        });
    }
    [HttpPost("reconciliation/run")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RunPaymentReconciliation([FromBody] HospitalPaymentRecoveryRequest request, CancellationToken cancellationToken)
    {
        if (HospitalId <= 0) return Forbid();
        if (request == null || request.PaymentSource != "Order" || request.OrderId is null or <= 0 || request.QrId.HasValue)
            return BadRequest(new { message = "Cashfree order recovery requires OrderId." });
        var order = await _db.HospitalPaymentOrders.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.OrderId && x.HospitalId == HospitalId, cancellationToken);
        if (order == null) return NotFound();
        return await VerifyOrderAsync(order, request.GatewayPaymentId, cancellationToken);
    }
    public sealed class HospitalPaymentRecoveryRequest
    {
        public string PaymentSource { get; set; } = "";
        public string GatewayPaymentId { get; set; } = "";
        public long? OrderId { get; set; }
        public long? QrId { get; set; }
    }

    // Bounded manual batch recovery. Each entry is independently validated using
    // the same merchant-scoped rules as the single-payment recovery endpoint.
    // Process sequentially to avoid concurrent operations on the scoped DbContext.
    [HttpPost("reconciliation/batch")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RunPaymentReconciliationBatch(
        [FromBody] HospitalPaymentRecoveryBatchRequest request,
        CancellationToken cancellationToken)
    {
        if (HospitalId <= 0) return Forbid();
        if (request?.Payments == null || request.Payments.Count is < 1 or > 25)
            return BadRequest(new { message = "Supply between 1 and 25 payment records." });

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var gatewayPaymentIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in request.Payments)
        {
            if (item == null || string.IsNullOrWhiteSpace(item.PaymentSource)
                || string.IsNullOrWhiteSpace(item.GatewayPaymentId)
                || item.GatewayPaymentId.Length > 150
                || item.GatewayPaymentId != item.GatewayPaymentId.Trim()
                || item.PaymentSource != "Order"
                || (item.PaymentSource == "Order" && (!item.OrderId.HasValue || item.OrderId <= 0 || item.QrId.HasValue))
                )
                return BadRequest(new { message = "Every item requires PaymentSource=Order, a valid gateway payment ID and OrderId. Historical standalone QR recovery is not supported." });
            var key = item.PaymentSource + ":" + (item.OrderId?.ToString() ?? item.QrId?.ToString())
                + ":" + item.GatewayPaymentId;
            if (!seen.Add(key))
                return BadRequest(new { message = "Duplicate recovery entries are not allowed." });
            // A gateway payment cannot be allocated to multiple invoices, even
            // when the caller supplies different source IDs or source types.
            if (!gatewayPaymentIds.Add(item.GatewayPaymentId))
                return BadRequest(new { message = "The same gateway payment ID cannot appear more than once in a batch." });
        }

        var results = new List<object>();
        var recoveredOrAllocated = 0;
        var verifiedNeedsAllocation = 0;
        var requiresAttention = 0;
        foreach (var item in request.Payments)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Reuse the single-item recovery action, including gateway checks.
                var response = await RunPaymentReconciliation(item, cancellationToken);

                var statusCode = response switch
                {
                    ObjectResult objectResult => objectResult.StatusCode ?? 200,
                    StatusCodeResult statusResult => statusResult.StatusCode,
                    _ => 200
                };

                // HTTP 200 does not necessarily mean the invoice is recovered:
                // QR verification can succeed while allocation is still pending.
                string? recoveryStatus = null;
                if (response is ObjectResult outcomeResponse && outcomeResponse.Value != null)
                {
                    var outcomeJson = JsonSerializer.SerializeToElement(outcomeResponse.Value);
                    if (outcomeJson.ValueKind == JsonValueKind.Object
                        && outcomeJson.TryGetProperty("status", out var statusElement)
                        && statusElement.ValueKind == JsonValueKind.String)
                        recoveryStatus = statusElement.GetString();
                }
                if (statusCode is >= 200 and < 300
                    && recoveryStatus is "Reconciled" or "AlreadyAllocated")
                    recoveredOrAllocated++;
                else if (statusCode is >= 200 and < 300
                    && recoveryStatus == "VerifiedNeedsAllocation")
                    verifiedNeedsAllocation++;
                else
                    requiresAttention++;
                results.Add(new
                {
                    item.PaymentSource,
                    item.OrderId,
                    item.QrId,
                    item.GatewayPaymentId,
                    httpStatus = statusCode,
                    outcome = response is ObjectResult obj ? obj.Value : null
                });
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Batch payment recovery failed for source {Source}, payment {PaymentId}",
                    item.PaymentSource, item.GatewayPaymentId);
                // Unknown gateway outcomes are never retried automatically.
                requiresAttention++;
                results.Add(new
                {
                    item.PaymentSource,
                    item.OrderId,
                    item.QrId,
                    item.GatewayPaymentId,
                    httpStatus = 502,
                    outcome = new { status = "ReviewRequired", message = "Recovery could not be completed; investigate before retrying." }
                });
            }
        }

        // Persist an operator audit summary, without storing gateway IDs or PII.
        // Failure to write an audit must not be reported as a successful audited run.
        AddHospitalPaymentAudit("HospitalPaymentReconciliationBatch",
            $"Total={results.Count}; RecoveredOrAlreadyAllocated={recoveredOrAllocated}; "
            + $"VerifiedNeedsAllocation={verifiedNeedsAllocation}; RequiresAttention={requiresAttention}");
        await _db.SaveChangesAsync(cancellationToken);

        return Ok(new
        {
            total = results.Count,
            recoveredOrAlreadyAllocated = recoveredOrAllocated,
            verifiedNeedsAllocation,
            requiresAttention,
            // Retain this legacy property for clients that consume it, but it
            // now counts only payments that are actually allocated.
            successfulChecks = recoveredOrAllocated,
            results
        });
    }

    public sealed class HospitalPaymentRecoveryBatchRequest
    {
        public List<HospitalPaymentRecoveryRequest> Payments { get; set; } = new();
    }
    [HttpGet("gateway-status")]
    public async Task<IActionResult> GetGatewayStatus(CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0)
            return Forbid();

        return await _orderService.GetGatewayStatusAsync(HospitalId, ct);
    }

    [HttpPost("orders")]
    public async Task<IActionResult> CreateOrder([FromBody] CreateHospitalPaymentOrderDto dto)
    {
        if (HospitalId <= 0)
            return Forbid();

        if (dto == null || dto.BillingId <= 0)
            return BadRequest(new { message = "Valid BillingId is required." });

        var bill = await _db.Billings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == dto.BillingId && x.HospitalId == HospitalId);

        if (bill == null)
            return NotFound(new { message = "Invoice not found for this hospital." });

        if (!CanAccessBill(bill))
            return Forbid();

        if (bill.Status is "Cancelled" or "Canceled" or "Voided")
            return Conflict(new { message = "Invoice is cancelled or voided." });

        // The shared service performs merchant checks, payment balance
        // calculations, reservations, idempotency and gateway order creation.
        IActionResult orderResult;
        try
        {
            orderResult = await _orderService.CreateAsync(
                HospitalId, bill, dto.Amount, dto.IdempotencyKey, HttpContext.RequestAborted);
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Unexpected error creating hospital payment order. HospitalId={HospitalId}, BillingId={BillingId}",
                HospitalId, bill.Id);
            return StatusCode(500, new
            {
                message = "Unable to create hospital payment order. Check server logs before retrying."
            });
        }

        if (orderResult is OkObjectResult okOrder && okOrder.Value != null)
        {
            var payload = JsonSerializer.SerializeToElement(okOrder.Value);
            if (payload.ValueKind == JsonValueKind.Object &&
                string.Equals(Value(payload, "mode"), PaymentModePolicy.LiveMode, StringComparison.Ordinal))
            {
                await TryPersistHospitalPaymentAuditAsync(
                    "Live Hospital Payment Order Created",
                    $"BillingId={bill.Id}; LocalOrderId={Value(payload, "localOrderId")}; Reused={payload.TryGetProperty("reused", out var r) && r.ValueKind == JsonValueKind.True}",
                    HttpContext.RequestAborted);
            }
        }
        return orderResult;
    }

    [HttpGet("bills/{billingId:int}/orders")]
    public async Task<IActionResult> GetBillingOrders(int billingId, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache";
        Response.Headers["Pragma"] = "no-cache";
        if (HospitalId <= 0)
            return Forbid();
        if (billingId <= 0)
            return BadRequest(new { message = "Valid billingId is required." });

        var bill = await _db.Billings.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == billingId && x.HospitalId == HospitalId, ct);
        if (bill == null)
            return NotFound(new { message = "Invoice not found for this hospital." });
        if (!CanAccessBill(bill))
            return Forbid();

        return await _orderService.GetBillingOrdersAsync(HospitalId, bill, ct);
    }

    [HttpPost("orders/{localOrderId}/cancel")]
    public async Task<IActionResult> CancelOrder(string localOrderId, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache";
        Response.Headers["Pragma"] = "no-cache";
        if (HospitalId <= 0)
            return Forbid();
        if (string.IsNullOrWhiteSpace(localOrderId) || !Guid.TryParseExact(localOrderId, "N", out _))
            return BadRequest(new { message = "Invalid local payment order ID." });

        var order = await _db.HospitalPaymentOrders.AsNoTracking()
            .SingleOrDefaultAsync(x => x.LocalOrderId == localOrderId && x.HospitalId == HospitalId, ct);
        if (order == null)
            return NotFound(new { message = "Payment order not found." });

        var bill = await _db.Billings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == order.BillingId && x.HospitalId == HospitalId, ct);
        if (bill == null || !CanAccessBill(bill) || bill.BranchId != order.BranchId || bill.PatientId != order.PatientId)
            return Forbid();

        return await _orderService.CancelUnpaidOrderAsync(HospitalId, bill, order, ct);
    }

    [HttpGet("orders/{localOrderId}")]
    public async Task<IActionResult> GetOrderStatus(string localOrderId)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache";
        Response.Headers["Pragma"] = "no-cache";
        if (HospitalId <= 0)
            return Forbid();

        var order = await _db.HospitalPaymentOrders
            .AsNoTracking()
            .FirstOrDefaultAsync(x =>
                x.LocalOrderId == localOrderId && x.HospitalId == HospitalId);

        if (order == null)
            return NotFound(new { message = "Payment order not found." });

        var bill = await _db.Billings
            .AsNoTracking()
            .FirstOrDefaultAsync(x =>
                x.Id == order.BillingId && x.HospitalId == HospitalId);

        if (bill == null || !CanAccessBill(bill) || bill.BranchId != order.BranchId || bill.PatientId != order.PatientId)
            return Forbid();

        var confirmed = await HasExactAllocationAsync(order, HttpContext.RequestAborted);
        var isExpired = order.ExpiresAt.HasValue && order.ExpiresAt.Value <= DateTime.UtcNow;
        var isTerminationPending = order.Status == "TerminationRequested";
        var isCancelled = order.Status == "Cancelled";
        var (availability, _) = isCancelled
            ? await _orderService.GetInvoiceAvailabilityAsync(HospitalId, bill, HttpContext.RequestAborted)
            : (null, null);
        var envAllowed = PaymentModePolicy.IsFinancialEnvironmentAllowed(null, _db, order.Mode);
        var canResumePayment = !confirmed && order.Status == "Pending" &&
            !isExpired && !string.IsNullOrWhiteSpace(order.PaymentSessionId) && envAllowed;
        var canCancelOrder = !confirmed && !isCancelled && !isTerminationPending &&
            order.Status is "Creating" or "Pending" or "QrInitiating" or "QrIssued" or "Expired" or "Failed";
        var requiresReview = order.Status == "ReviewRequired" || (order.Status == "Captured" && !confirmed);

        return Ok(new
        {
            paymentConfirmed = confirmed,
            financialAllocationCompleted = confirmed,
            isSandbox = order.Mode == "Test",
            realPaymentConfirmed = confirmed && order.Mode == "Live",
            requiresManualReview = requiresReview,
            requiresReconciliation = requiresReview || isTerminationPending,
            terminationRequested = isTerminationPending,
            canCancelOrder,
            canVerify = !confirmed && !isCancelled,
            canResumePayment,
            canRetryPayment = availability?.CanRetryPayment ?? false,
            reservationReleased = isCancelled,
            reservationReleaseConfirmed = isCancelled,
            availableAmount = availability?.AvailableAmount,
            reservedAmount = availability?.ReservedAmount,
            outstandingAmount = availability?.OutstandingAmount,
            order.Mode,
            order.ExpiresAt,
            isExpired,
            billingStatus = bill.Status,
            order.LocalOrderId,
            gatewayOrderId = order.GatewayOrderId,
            order.BillingId,
            order.Amount,
            order.Currency,
            order.Status,
            order.GatewayPaymentId,
            order.CreatedAt,
            order.PaidAt,
            message = confirmed
                ? "Payment verified and allocated."
                : isCancelled
                    ? "Order cancelled and reservation released."
                    : isTerminationPending
                        ? "Waiting for Cashfree cancellation confirmation."
                        : "Awaiting verified payment confirmation."
        });
    }
    public sealed class VerifyCashfreePaymentRequest
    {
        public string LocalOrderId { get; set; } = "";
        public string? CashfreePaymentId { get; set; }
    }

    [HttpPost("verify")]
    public async Task<IActionResult> Verify([FromBody] VerifyCashfreePaymentRequest dto, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache";
        Response.Headers["Pragma"] = "no-cache";
        if (HospitalId <= 0) return Forbid();
        if (dto == null || string.IsNullOrWhiteSpace(dto.LocalOrderId))
            return BadRequest(new { message = "Valid LocalOrderId is required." });

        var localOrderId = dto.LocalOrderId.Trim();
        if (localOrderId.Length > 80)
            return BadRequest(new { message = "Invalid LocalOrderId." });

        var paymentId = string.IsNullOrWhiteSpace(dto.CashfreePaymentId)
            ? null
            : dto.CashfreePaymentId.Trim();

        var order = await _db.HospitalPaymentOrders.AsNoTracking()
            .SingleOrDefaultAsync(x => x.LocalOrderId == localOrderId && x.HospitalId == HospitalId, ct);
        if (order == null) return NotFound(new { message = "Payment order not found." });
        var bill = await _db.Billings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == order.BillingId && x.HospitalId == HospitalId, ct);
        if (bill == null || !CanAccessBill(bill) || bill.BranchId != order.BranchId || bill.PatientId != order.PatientId) return Forbid();
        return await VerifyOrderAsync(order, paymentId, ct);
    }

    private static bool ValidId(string? id) => !string.IsNullOrWhiteSpace(id) &&
        id.Length <= 150 && id == id.Trim();

    private Task<bool> HasExactAllocationAsync(HospitalPaymentOrder order, CancellationToken ct) =>
        _allocationService.HasExactOrderAllocationAsync(order, ct);

    private async Task<IActionResult> VerifyOrderAsync(HospitalPaymentOrder order, string? paymentId, CancellationToken ct)
    {
        if (order.Status == "Cancelled")
        {
            var cancelledBill = await _db.Billings.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == order.BillingId && x.HospitalId == order.HospitalId, ct);
            var (availability, _) = cancelledBill != null
                ? await _orderService.GetInvoiceAvailabilityAsync(order.HospitalId, cancelledBill, ct)
                : (null, null);
            return Ok(new
            {
                order.LocalOrderId,
                gatewayOrderId = order.GatewayOrderId,
                status = "Cancelled",
                gatewayOrderStatus = "TERMINATED",
                requiresReconciliation = false,
                terminationRequested = false,
                canCancelOrder = false,
                canVerify = false,
                canResumePayment = false,
                canRetryPayment = availability?.CanRetryPayment ?? false,
                reservationReleased = true,
                reservationReleaseConfirmed = true,
                availableAmount = availability?.AvailableAmount,
                reservedAmount = availability?.ReservedAmount,
                outstandingAmount = availability?.OutstandingAmount,
                paymentConfirmed = false,
                message = "Payment order is cancelled and its invoice balance is released."
            });
        }

        var result = await _allocationService.VerifyAndAllocateOrderAsync(order, paymentId, ct);
        if (result.StatusCode == 200 && string.Equals(order.Mode, PaymentModePolicy.LiveMode, StringComparison.Ordinal))
        {
            await TryPersistHospitalPaymentAuditAsync(
                "Live Hospital Payment Verified",
                $"BillingId={order.BillingId}; LocalOrderId={order.LocalOrderId}; GatewayPaymentId={result.GatewayPaymentId}",
                ct);
        }

        if (result.StatusCode == 409 && result.Status == "AwaitingPayment")
        {
            var bill = await _db.Billings.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == order.BillingId && x.HospitalId == order.HospitalId, ct);
            if (bill != null)
            {
                var isQr = (order.IdempotencyKey?.StartsWith("qr:", StringComparison.OrdinalIgnoreCase) ?? false) ||
                           order.Status is "QrInitiating" or "QrIssued";
                return await _orderService.ReconcileOrderAsync(order.HospitalId, bill, order, isQr, waitForPayment: false, ct);
            }
        }

        return result.StatusCode switch
        {
            200 => Ok(new
            {
                status = result.Status,
                paymentStatus = result.PaymentStatus,
                order.LocalOrderId,
                gatewayOrderId = order.GatewayOrderId,
                gatewayPaymentId = result.GatewayPaymentId,
                order.Mode,
                isSandbox = order.Mode == "Test",
                paymentConfirmed = true,
                financialAllocationCompleted = true,
                realPaymentConfirmed = order.Mode == "Live",
                gatewayOrderStatus = "PAID",
                gatewayPaymentStatus = "SUCCESS",
                terminationRequested = false,
                requiresReconciliation = false,
                canCancelOrder = false,
                canVerify = false,
                canResumePayment = false,
                canRetryPayment = false,
                reservationReleased = false,
                message = result.Message
            }),
            400 => BadRequest(new
            {
                order.LocalOrderId,
                status = order.Status,
                paymentConfirmed = false,
                reservationReleased = false,
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = true,
                canResumePayment = false,
                canRetryPayment = false,
                message = result.Message
            }),
            502 => StatusCode(502, new
            {
                order.LocalOrderId,
                status = result.Status,
                paymentConfirmed = false,
                reservationReleased = false,
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = true,
                canResumePayment = false,
                canRetryPayment = false,
                message = result.Message
            }),
            _ => Conflict(new
            {
                order.LocalOrderId,
                status = result.Status,
                paymentConfirmed = false,
                reservationReleased = false,
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = true,
                canResumePayment = false,
                canRetryPayment = false,
                message = result.Message
            })
        };
    }

    [AllowAnonymous]
    [HttpPost("webhooks/cashfree/{mode}")]
    [RequestSizeLimit(CashfreeWebhookRequestReader.MaxWebhookBodyBytes)]
    public async Task<IActionResult> Webhook(string mode,
        [FromServices] HospitalPaymentLinkService linkService,
        [FromServices] HospitalPaymentWebhookService webhookService, CancellationToken ct)
    {
        if (mode is not ("Test" or "Live")) return BadRequest();
        var (payload, error) = await CashfreeWebhookRequestReader.TryReadSignedPayloadAsync(
            Request, Response, ct);
        if (error != null)
            return error;

        return await webhookService.ProcessWebhookAsync(
            mode,
            payload!.RawBytes,
            payload.Timestamp,
            payload.Signature,
            linkService,
            ct);
    }

    // Initiate a full or partial refund against an existing captured payment.
    // The service owns durable refund identity, balance reservations, gateway
    // idempotency and independent reconciliation. This action never credits
    // or debits an invoice directly.
    [HttpPost("transactions/{transactionId:long}/refunds")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Refund(
        [FromRoute] long transactionId,
        [FromBody] CreateHospitalRefundDto dto,
        [FromServices] HospitalPaymentRefundService refundService,
        CancellationToken cancellationToken)
    {
        Response.Headers["Cache-Control"] = "no-store";

        var hospitalId = HospitalId;
        if (hospitalId <= 0 || !User.IsInRole("Admin"))
            return Forbid();

        if (!int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier),
                out var userId) || userId <= 0)
            return Forbid();

        if (transactionId <= 0 || dto == null)
            return BadRequest(new { status = "Invalid", message = "Valid transaction ID and refund request are required." });

        if (dto.Amount.HasValue && (dto.Amount.Value <= 0m ||
            decimal.Round(dto.Amount.Value, 2) != dto.Amount.Value))
            return BadRequest(new { status = "Invalid", message = "Refund amount must be positive with at most two decimal places." });

        var key = dto.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(key) || key.Length > 100 || key != key.Trim())
            return BadRequest(new { status = "Invalid", message = "A stable refund idempotency key is required." });

        var header = Request.Headers["Idempotency-Key"];
        if (header.Count > 1 || (header.Count == 1 &&
            !string.Equals(header[0], key, StringComparison.Ordinal)))
            return BadRequest(new { status = "Invalid", message = "Conflicting refund idempotency keys." });

        if (dto.Reason?.Length > 300)
            return BadRequest(new { status = "Invalid", message = "Refund reason cannot exceed 300 characters." });

        cancellationToken.ThrowIfCancellationRequested();

        var payment = await _db.HospitalPaymentTransactions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == transactionId &&
                x.HospitalId == hospitalId, cancellationToken);
        if (payment == null)
            return NotFound(new { status = "NotFound", message = "Hospital payment transaction not found." });

        var bill = await _db.Billings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == payment.BillingId &&
                x.HospitalId == hospitalId, cancellationToken);
        if (bill == null || !CanAccessBill(bill))
            return Forbid();

        try
        {
            var result = await refundService.CreateAsync(
                hospitalId, transactionId, dto.Amount, dto.Reason,
                key, userId, cancellationToken);

            // A pending or uncertain refund is not a successful refund.
            // Keep the returned refund ID so the client can reconcile it
            // rather than submitting a second refund with a new key.
            return result.Status switch
            {
                "processed" or "SUCCESS" => Ok(result),
                "Requested" or "Processing" or "pending" or "PENDING" => Accepted(result),
                "Invalid" => BadRequest(result),
                "NotFound" => NotFound(result),
                "Conflict" or "ReviewRequired" => Conflict(result),
                "GatewayUnavailable" => StatusCode(502, result),
                "failed" or "FAILED" => UnprocessableEntity(result),
                _ => Conflict(result)
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A reservation or remote refund may already exist. Do not retry
            // a financial mutation automatically after an unknown outcome.
            _db.ChangeTracker.Clear();
            _logger.LogError(ex,
                "Hospital refund request could not be confirmed. HospitalId={HospitalId}, TransactionId={TransactionId}",
                hospitalId, transactionId);
            return StatusCode(502, new
            {
                status = "ReviewRequired",
                message = "Refund outcome could not be confirmed. Check the existing refund or retry only with the same idempotency key."
            });
        }
    }

    [HttpPost("refunds/reconcile")]
    [HttpPost("refunds/{refundId:long}/reconcile")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ReconcileRefund(
        [FromRoute] long? refundId,
        [FromQuery(Name = "refundId")] long? queryRefundId,
        [FromServices] HospitalRefundReconciliationService reconciliation,
        CancellationToken cancellationToken)
    {
        if (HospitalId <= 0) return Forbid();
        if (refundId.HasValue && queryRefundId.HasValue && refundId != queryRefundId)
            return BadRequest(new { message = "Conflicting refund IDs." });
        var id = refundId ?? queryRefundId;
        if (id is null or <= 0) return BadRequest(new { message = "Valid refund ID required." });
        var result = await reconciliation.ReconcileAsync(HospitalId, id.Value, cancellationToken);
        return result.Outcome switch
        {
            "Reconciled" => Ok(result),
            "NotFound" => NotFound(result),
            "Invalid" => BadRequest(result),
            "GatewayUnavailable" => StatusCode(502, result),
            _ => Conflict(result)
        };
    }

    // Dispute evidence and blocked requests may be persisted. Never report a
    // successful financial mutation when the gateway action is disabled.
    private IActionResult DisputeResponse(HospitalPaymentDisputeService.DisputeResult result)
    {
        Response.Headers["Cache-Control"] = "no-store";
        return result.Status switch
        {
            "Success" or "PaymentVerified" or "RemoteEvidenceRetrieved" or "LocallyEligible" => Ok(result),
            "Forbidden" => Forbid(),
            "Unauthorized" => Unauthorized(result),
            "Invalid" => BadRequest(result),
            "NotFound" => NotFound(result),
            "GatewayUnavailable" => StatusCode(502, result),
            "IntegrationPending" => StatusCode(503, result),
            _ => Conflict(result)
        };
    }

    // Admin-only inbox metadata; never return raw payloads or credentials.
    [HttpGet("webhooks/disputes/inbox")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetDisputeWebhookInbox(
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        [FromQuery] string? mode = null, CancellationToken ct = default)
    {
        if (HospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        Response.Headers["Cache-Control"] = "no-store";
        if (page is < 1 or > 100000 || pageSize is < 1 or > 100 ||
            (mode != null && mode is not ("Test" or "Live")))
            return BadRequest(new { message = "Invalid pagination or mode." });
        var query = _db.Set<HospitalPaymentWebhookEvent>().AsNoTracking().Where(x =>
            x.HospitalId == HospitalId && x.Provider == "Cashfree" &&
            x.EventCategory == HospitalPaymentWebhookEvent.CategoryDispute);
        if (mode != null) query = query.Where(x => x.Mode == mode);
        var total = await query.CountAsync(ct);
        var events = await query.OrderByDescending(x => x.ReceivedAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new {
                x.Id,
                x.EventType,
                x.Mode,
                x.GatewayDisputeId,
                x.HospitalPaymentDisputeId,
                x.HospitalPaymentTransactionId,
                x.ProcessingStatus,
                x.SignatureVerified,
                x.RequiresManualReview,
                x.DuplicateDeliveryCount,
                x.ReceivedAt,
                x.LastReceivedAtUtc,
                x.ProcessedAt,
                x.GatewayVerified,
                x.FinancialImpactApplied
            })
            .ToListAsync(ct);
        return Ok(new { hospitalId = HospitalId, page, pageSize, total, events });
    }

    // Recover a previously authenticated inbox event; never accept client payloads
    // or apply financial adjustments through this endpoint.
    [HttpPost("webhooks/disputes/inbox/{eventId:long}/recover")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RecoverDisputeInboxEvent(long eventId,
        [FromServices] HospitalPaymentDisputeService service, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        if (eventId <= 0) return BadRequest(new { message = "Valid inbox event ID required." });
        return DisputeResponse(await service.RecoverInboxEventAsync(HospitalId, eventId, ct));
    }

    // Admin-only verified dispute discovery and persistence for manual review.
    // The hospital identity comes from the authenticated token, not the caller body.
    [HttpPost("transactions/{transactionId:long}/disputes/discover")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DiscoverPaymentDisputes(long transactionId,
        [FromServices] HospitalPaymentDisputeService service, CancellationToken ct)
    {
        if (HospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        if (transactionId <= 0) return BadRequest(new { message = "Valid transaction ID required." });
        return DisputeResponse(await service.DiscoverAsync(HospitalId, transactionId, ct));
    }

    [HttpGet("disputes/paged")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetPagedDisputes(
        [FromServices] HospitalPaymentDisputeService service,
        CancellationToken ct, [FromQuery] string? status = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50)
    {
        if (HospitalId <= 0) return Forbid();
        return DisputeResponse(await service.GetDisputesAsync(HospitalId, status, page, pageSize, ct));
    }

    [HttpGet("disputes/{disputeId:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetDispute(long disputeId,
        [FromServices] HospitalPaymentDisputeService service, CancellationToken ct)
    {
        if (HospitalId <= 0) return Forbid();
        return DisputeResponse(await service.GetDisputeAsync(HospitalId, disputeId, ct));
    }

    [HttpPost("disputes/{disputeId:long}/verify-payment")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> VerifyDisputePayment(long disputeId,
        [FromServices] HospitalPaymentDisputeService service, CancellationToken ct)
    {
        if (HospitalId <= 0) return Forbid();
        return DisputeResponse(await service.VerifyOriginalPaymentAsync(HospitalId, disputeId, ct));
    }

    [HttpPost("disputes/{disputeId:long}/reconcile")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ReconcileDispute(long disputeId,
        [FromServices] HospitalPaymentDisputeService service, CancellationToken ct)
    {
        if (HospitalId <= 0) return Forbid();
        // RemoteEvidenceRetrieved means verified evidence, not a settled dispute.
        return DisputeResponse(await service.ReconcileAsync(HospitalId, disputeId, ct));
    }

    [HttpPost("disputes/{disputeId:long}/validate-action")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ValidateDisputeAction(long disputeId,
        [FromQuery] string action, [FromServices] HospitalPaymentDisputeService service,
        CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0 || !User.IsInRole("Admin") ||
            !int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || userId <= 0)
            return Forbid();
        if (disputeId <= 0 || action is not ("Accept" or "Contest" or "SubmitEvidence"))
            return BadRequest(new { status = "Invalid", message = "Valid dispute ID and action required." });
        return DisputeResponse(await service.ValidateActionAsync(HospitalId, disputeId, action, ct));
    }

    private async Task<IActionResult> CheckDisabledDisputeActionAsync(long disputeId,
        string action, HospitalPaymentDisputeService service, CancellationToken ct)
    {
        if (HospitalId <= 0 || !User.IsInRole("Admin") ||
            !int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || userId <= 0)
            return Forbid();
        var result = await service.ValidateActionAsync(HospitalId, disputeId, action, ct);
        if (result.Status != "LocallyEligible") return DisputeResponse(result);
        return DisputeResponse(new HospitalPaymentDisputeService.DisputeResult(
            "IntegrationPending", "Gateway action disabled. No evidence was submitted and no financial changes were made.",
            disputeId, new
            {
                action,
                localEligibilityVerified = true,
                gatewayActionEligibilityVerified = false,
                gatewayActionPerformed = false,
                evidenceStored = false,
                financialImpactChanged = false
            }));
    }

    [HttpPost("disputes/{disputeId:long}/documents")]
    [Authorize(Roles = "Admin")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    public async Task<IActionResult> UploadDisputeEvidence(
        [FromRoute] long disputeId, IFormFile file,
        [FromServices] HospitalPaymentDisputeService service, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0 || !User.IsInRole("Admin") ||
            !int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || userId <= 0)
            return Forbid();
        if (disputeId <= 0 || !TryReadDisputeActionKey(out _))
            return BadRequest(new { message = "Valid dispute ID and a single Idempotency-Key header are required." });
        if (file == null || file.Length <= 0 || file.Length > 10 * 1024 * 1024)
            return BadRequest(new { message = "Valid evidence file required." });
        // Do not read, persist or transmit patient documents at this stage.
        return await CheckDisabledDisputeActionAsync(disputeId, "SubmitEvidence", service, ct);
    }

    // Only the authenticated hospital administrator can record a dispute action.
    // The service records blocked requests; it does not perform remote mutations yet.
    [HttpPost("disputes/{disputeId:long}/contest")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ContestDispute(long disputeId,
        [FromBody] ContestPaymentDisputeDto dto,
        [FromServices] HospitalPaymentDisputeService service, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0 || !User.IsInRole("Admin") ||
            !int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || userId <= 0)
            return Forbid();
        if (disputeId <= 0 || dto == null || string.IsNullOrWhiteSpace(dto.Summary) || dto.Summary.Length > 2000)
            return BadRequest(new { message = "Valid dispute ID and contest summary (maximum 2000 characters) required." });
        if (!TryReadDisputeActionKey(out var key))
            return BadRequest(new { message = "A single valid Idempotency-Key header is required." });
        // The current service cannot persist or fingerprint evidence references
        // or partial contest amounts. Reject these rather than silently ignoring them.
        if (dto.Amount.HasValue || (dto.DocumentIds != null && dto.DocumentIds.Count > 0) ||
            (!string.IsNullOrEmpty(dto.EvidenceType) && dto.EvidenceType != "billing_proof"))
            return StatusCode(503, new { status = "IntegrationPending", message = "Contest amount and evidence handling are not enabled; no request recorded or submitted." });
        return DisputeResponse(await service.ContestAsync(HospitalId, disputeId, userId,
            dto.Summary, key, ct));
    }

    [HttpPost("disputes/{disputeId:long}/accept")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> AcceptDispute(long disputeId,
        [FromServices] HospitalPaymentDisputeService service, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0 || !User.IsInRole("Admin") ||
            !int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || userId <= 0)
            return Forbid();
        if (disputeId <= 0 || !TryReadDisputeActionKey(out var key))
            return BadRequest(new { message = "Valid dispute ID and a single Idempotency-Key header are required." });
        // Preserve the existing bodyless acceptance route. No patient data in query strings.
        return DisputeResponse(await service.AcceptAsync(HospitalId, disputeId, userId,
            null, key, ct));
    }

    private bool TryReadDisputeActionKey(out string key)
    {
        key = "";
        var values = Request.Headers["Idempotency-Key"];
        if (values.Count != 1 || string.IsNullOrWhiteSpace(values[0])) return false;
        var value = values[0]!;
        if (value.Length > 100 || !System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[A-Za-z0-9_-]+\z"))
            return false;
        key = value;
        return true;
    }

    // Latest local action summary. Durable records are available separately;
    // neither a summary nor a history entry implies a financial posting.
    [HttpGet("disputes/{disputeId:long}/action-status")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetDisputeActionStatus(long disputeId, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        if (disputeId <= 0) return BadRequest(new { message = "Valid dispute ID required." });
        var d = await _db.HospitalPaymentDisputes.AsNoTracking()
            .Where(x => x.Id == disputeId && x.HospitalId == HospitalId)
            .Select(x => new
            {
                x.Id,
                x.Provider,
                x.Mode,
                x.Status,
                x.GatewayStatus,
                x.EvidenceDueBy,
                x.RequiresManualReview,
                x.LastRequestedAction,
                x.LastActionStatus,
                x.LastActionRequestedAtUtc,
                x.LastActionCompletedAtUtc,
                x.LastActionRequestedByUserId,
                x.FinancialImpactApplied
            }).SingleOrDefaultAsync(ct);
        if (d == null) return NotFound(new { message = "Dispute not found." });
        return Ok(new
        {
            dispute = d,
            gatewayActionsEnabled = false,
            durableActionHistoryAvailable = true,
            note = "Latest local summary only; use the actions endpoint for durable records. Legacy requests may not have history. Gateway actions remain disabled."
        });
    }

    // Durable local action history. This is read-only and does not execute a gateway action.
    [HttpGet("disputes/{disputeId:long}/actions")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetDisputeActions(
        [FromRoute] long disputeId,
        [FromServices] HospitalPaymentDisputeActionService actionService,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        Response.Headers["Cache-Control"] = "no-store";
        var hospitalId = HospitalId;
        if (hospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        if (disputeId <= 0 || page is < 1 or > 100000 || pageSize is < 1 or > 100)
            return BadRequest(new { message = "Invalid dispute ID or pagination." });
        return DisputeResponse(await actionService.GetHistoryAsync(hospitalId, disputeId, page, pageSize, ct));
    }

    [HttpGet("disputes/{disputeId:long}/actions/{actionId:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetDisputeAction(
        [FromRoute] long disputeId, [FromRoute] long actionId, CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        var hospitalId = HospitalId;
        if (hospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        if (disputeId <= 0 || actionId <= 0)
            return BadRequest(new { message = "Valid dispute and action IDs are required." });
        var action = await _db.Set<HospitalPaymentDisputeAction>().AsNoTracking()
            .Where(x => x.Id == actionId && x.HospitalPaymentDisputeId == disputeId &&
                x.HospitalId == hospitalId && x.Dispute.HospitalId == hospitalId)
            .Select(x => new
            {
                x.Id,
                x.HospitalPaymentDisputeId,
                x.ActionType,
                x.Status,
                x.RequestedByUserId,
                x.RequestedAtUtc,
                x.CompletedAtUtc,
                x.SubmittedAtUtc,
                x.VerifiedAtUtc,
                x.GatewayActionPerformed,
                x.GatewayActionVerified,
                x.RequiresManualReview,
                x.FailureCode,
                isConfirmed = x.Status == "Confirmed" && x.GatewayActionPerformed &&
                    x.GatewayActionVerified && x.VerifiedAtUtc.HasValue,
                isPending = x.Status == "Requested" || x.Status == "Processing" ||
                    x.Status == "Submitted" || x.Status == "Unknown" || x.Status == "ReviewRequired",
                isBlocked = x.Status == "Blocked"
            }).SingleOrDefaultAsync(ct);
        if (action == null) return NotFound(new { message = "Dispute action not found." });
        return Ok(new { action, gatewayActionsEnabled = false });
    }

    // Read-only exposure estimate, not a settlement or chargeback adjustment.
    [HttpGet("disputes/{disputeId:long}/financial-exposure")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetDisputeFinancialExposure(long disputeId,
        [FromServices] HospitalPaymentDisputeService service, CancellationToken ct)
    {
        if (HospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        if (disputeId <= 0) return BadRequest(new { message = "Valid dispute ID required." });
        return DisputeResponse(await service.ReviewFinancialExposureAsync(HospitalId, disputeId, ct));
    }

    // Refresh verified chargeback evidence and calculate exposure only.
    // No financial postings, invoice changes or gateway dispute actions.
    [HttpPost("disputes/{disputeId:long}/chargeback/reconcile")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ReconcileChargeback(
        [FromRoute] long disputeId,
        [FromServices] HospitalChargebackReconciliationService service,
        CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        var hospitalId = HospitalId;
        if (hospitalId <= 0 || !User.IsInRole("Admin") ||
            !int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || userId <= 0)
            return Forbid();
        if (disputeId <= 0)
            return BadRequest(new { message = "Valid local dispute ID required." });

        var result = await service.ReconcileAsync(hospitalId, disputeId, ct);
        return result.Status switch
        {
            "Forbidden" => Forbid(),
            "Invalid" => BadRequest(result),
            "NotFound" => NotFound(result),
            "GatewayUnavailable" => StatusCode(502, result),
            "IntegrationPending" => StatusCode(503, result),
            // The current service never confirms a financial posting.
            // Return its review details without reporting a completed chargeback.
            _ => Conflict(result)
        };
    }

    // Candidate import is intentionally gated separately from financial posting.
    // Only the authenticated hospital can select its existing settlement record.
    [HttpPost("settlements/{settlementRecordId:long}/chargeback/candidates/import")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ImportChargebackCandidates(
        [FromRoute] long settlementRecordId,
        [FromServices] HospitalChargebackAdjustmentService service,
        [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration,
        CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        var hospitalId = HospitalId;
        if (hospitalId <= 0 || !User.IsInRole("Admin") ||
            !int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) || userId <= 0)
            return Forbid();
        if (settlementRecordId <= 0)
            return BadRequest(new { message = "Valid local settlement record ID required." });
        if (!SettlementFlag(configuration, "Payments:HospitalSettlementReconciliation:CashfreeEvidenceVerified") ||
            !SettlementFlag(configuration, "Payments:HospitalChargebacks:CandidateImportEnabled"))
            return StatusCode(503, new
            {
                status = "IntegrationPending",
                message = "Chargeback candidate import is disabled pending settlement contract verification."
            });
        var result = await service.ImportCandidatesAsync(hospitalId, settlementRecordId, ct);
        return ChargebackAdjustmentResponse(result);
    }

    // Read-only history. Candidate amounts must not be used as posted losses.
    [HttpGet("settlements/{settlementRecordId:long}/chargeback/adjustments")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetChargebackAdjustments(
        [FromRoute] long settlementRecordId,
        [FromServices] HospitalChargebackAdjustmentService service,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        Response.Headers["Cache-Control"] = "no-store";
        var hospitalId = HospitalId;
        if (hospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        if (settlementRecordId <= 0 || page is < 1 or > 100000 || pageSize is < 1 or > 100)
            return BadRequest(new { message = "Invalid settlement ID or pagination." });
        var result = await service.GetAdjustmentsAsync(hospitalId, settlementRecordId, page, pageSize, ct);
        return ChargebackAdjustmentResponse(result);
    }

    private IActionResult ChargebackAdjustmentResponse(HospitalChargebackAdjustmentService.Result result)
        => result.Status switch
        {
            "Success" or "CandidatesRecorded" => Ok(result),
            "Forbidden" => Forbid(),
            "Invalid" => BadRequest(result),
            "NotFound" => NotFound(result),
            "IntegrationPending" => StatusCode(503, result),
            "GatewayUnavailable" => StatusCode(502, result),
            _ => Conflict(result)
        };

    // Manual summary import uses the same conservative eligibility rules as the
    // background worker. It never accepts settlement amounts from the caller.
    [HttpPost("settlements/sync")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> SyncSettlements(
        [FromQuery] DateTime from,
        [FromQuery] DateTime to,
        [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration,
        [FromServices] ICashfreeSettlementSummaryProvider provider,
        CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        if (!SettlementFlag(configuration, "Payments:SettlementSync:Enabled") ||
            !SettlementFlag(configuration, "Payments:SettlementSync:CashfreeSummaryVerified"))
            return StatusCode(503, new { status = "IntegrationPending", message = "Settlement import is disabled." });

        // Interpret calendar dates as UTC, inclusive of the final date.
        if (to.Date == DateTime.MaxValue.Date || to.Date < from.Date ||
            (to.Date - from.Date).TotalDays >= 93)
            return BadRequest(new { message = "Supply a valid date range of at most 93 days." });
        var start = DateTime.SpecifyKind(from.Date, DateTimeKind.Utc);
        var end = DateTime.SpecifyKind(to.Date.AddDays(1), DateTimeKind.Utc);
        if (end > DateTime.UtcNow) end = DateTime.UtcNow;
        if (start >= end) return BadRequest(new { message = "Date range is in the future." });

        var hospitalId = HospitalId;
        try
        {
            var merchant = await _db.HospitalMerchantSettings.AsNoTracking()
                .SingleOrDefaultAsync(x => x.HospitalId == hospitalId, ct);
            if (merchant == null || merchant.Provider != "Cashfree" || merchant.Mode != "Live" ||
                !merchant.IsEnabled || !merchant.IsCredentialVerified || merchant.KycStatus != "Approved" ||
                string.IsNullOrWhiteSpace(merchant.ProviderMerchantAccountId))
                return Conflict(new { message = "An eligible Live Cashfree merchant is required." });

            var credentials = await _db.CashfreeMerchantCredentials.AsNoTracking()
                .Where(x => x.HospitalId == hospitalId && x.MerchantType == "Hospital" &&
                    x.Mode == "Live").Take(2).ToListAsync(ct);
            if (credentials.Count != 1 ||
                !credentials[0].CanUseForNewPayments("Hospital", hospitalId, "Live"))
                return Conflict(new { message = "Merchant credential history requires review." });
            var credential = credentials[0];

            var account = merchant.ProviderMerchantAccountId;
            if (await _db.HospitalMerchantSettings.AsNoTracking().CountAsync(x =>
                    x.Provider == "Cashfree" && x.Mode == "Live" && x.ProviderMerchantAccountId == account, ct) != 1 ||
                await _db.CmsOwnerMerchantSettings.AsNoTracking().AnyAsync(x =>
                    x.Provider == "Cashfree" && x.Mode == "Live" && x.ProviderMerchantAccountId == account, ct))
                return Conflict(new { message = "Merchant ownership is ambiguous." });

            var summaries = await provider.FetchAsync("Hospital", hospitalId, "Live",
                credential.Id, start, end, ct);
            if (summaries == null || summaries.Count > 10000)
                return StatusCode(502, new { message = "Invalid settlement batch." });

            var unique = new Dictionary<string, CashfreeSettlementSummary>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in summaries)
            {
                if (item == null || !ValidId(item.Id) || !ValidId(item.Utr) ||
                    item.Status != "processed" || item.CreatedAt.Kind != DateTimeKind.Utc ||
                    item.CreatedAt < start || item.CreatedAt > end || item.Amount <= 0m ||
                    item.Fees < 0m || item.Tax < 0m ||
                    new[] { item.Amount, item.Fees, item.Tax }.Any(x => decimal.Round(x, 2) != x))
                    return StatusCode(502, new { message = "Invalid settlement evidence; no records imported." });
                if (unique.TryGetValue(item.Id, out var previous) && previous != item)
                    return Conflict(new { message = "Conflicting settlement identities." });
                unique[item.Id] = item;
            }

            await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var eligible = await _db.HospitalMerchantSettings.AsNoTracking().AnyAsync(x =>
                x.HospitalId == hospitalId && x.Provider == "Cashfree" && x.Mode == "Live" &&
                x.IsEnabled && x.IsCredentialVerified && x.KycStatus == "Approved" &&
                x.ProviderMerchantAccountId == account, ct);
            var sameCredential = await _db.CashfreeMerchantCredentials.AsNoTracking().AnyAsync(x =>
                x.Id == credential.Id && x.HospitalId == hospitalId && x.MerchantType == "Hospital" &&
                x.Mode == "Live" && x.IsActive && x.IsVerified && x.RetiredAt == null &&
                x.EncryptedAppId == credential.EncryptedAppId &&
                x.EncryptedSecretKey == credential.EncryptedSecretKey, ct);
            if (!eligible || !sameCredential ||
                await _db.CashfreeMerchantCredentials.CountAsync(x => x.HospitalId == hospitalId &&
                    x.MerchantType == "Hospital" && x.Mode == "Live", ct) != 1 ||
                await _db.HospitalMerchantSettings.CountAsync(x => x.Provider == "Cashfree" &&
                    x.Mode == "Live" && x.ProviderMerchantAccountId == account, ct) != 1 ||
                await _db.CmsOwnerMerchantSettings.AnyAsync(x => x.Provider == "Cashfree" &&
                    x.Mode == "Live" && x.ProviderMerchantAccountId == account, ct))
                return Conflict(new { message = "Merchant mapping changed during import." });

            var added = 0;
            var existing = 0;
            var conflicts = 0;
            var now = DateTime.UtcNow;
            foreach (var item in unique.Values)
            {
                var row = await _db.HospitalGatewaySettlements.SingleOrDefaultAsync(x =>
                    x.HospitalId == hospitalId && x.Mode == "Live" && x.SettlementId == item.Id, ct);
                if (row != null)
                {
                    if (row.Provider != "Cashfree" || row.CashfreeCredentialId != credential.Id ||
                        row.CfSettlementId != item.Id || row.ProviderMerchantAccountId != account ||
                        row.Amount != item.Amount || row.FeeAmount != item.Fees ||
                        row.TaxAmount != item.Tax || row.Utr != item.Utr ||
                        row.Status != item.Status || row.SettledAt != item.CreatedAt)
                        conflicts++;
                    else existing++;
                    continue; // Never overwrite or relabel historical settlements.
                }

                _db.HospitalGatewaySettlements.Add(new HospitalGatewaySettlement
                {
                    HospitalId = hospitalId,
                    Mode = "Live",
                    Provider = "Cashfree",
                    CashfreeCredentialId = credential.Id,
                    ProviderMerchantAccountId = account,
                    SettlementId = item.Id,
                    CfSettlementId = item.Id,
                    Currency = "INR",
                    Status = item.Status,
                    Amount = item.Amount,
                    NetAmount = item.Amount,
                    FeeAmount = item.Fees,
                    TaxAmount = item.Tax,
                    Utr = item.Utr,
                    SettledAt = item.CreatedAt,
                    GatewayProcessedAtUtc = item.CreatedAt,
                    SyncedAt = now,
                    LastSuccessfulSyncAtUtc = now,
                    LastGatewayCheckAtUtc = now,
                    GatewayVerified = true,
                    GatewayVerifiedAtUtc = now,
                    ReconciliationStatus = "Pending",
                    UpdatedAtUtc = now
                });
                added++;
            }
            if (!SettlementFlag(configuration, "Payments:SettlementSync:Enabled") ||
                !SettlementFlag(configuration, "Payments:SettlementSync:CashfreeSummaryVerified"))
                return StatusCode(503, new { message = "Settlement import disabled during execution." });

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Ok(new
            {
                status = conflicts == 0 ? "Imported" : "ReviewRequired",
                added,
                existing,
                conflicts,
                transactionReconciliationCompleted = false,
                bankPayoutIndependentlyVerified = false
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning("Manual settlement import failed. HospitalId={HospitalId}, ErrorType={ErrorType}",
                hospitalId, ex.GetType().Name);
            return StatusCode(502, new { status = "ReviewRequired", message = "Import outcome unavailable; check existing records before retrying." });
        }
    }

    private static bool SettlementFlag(Microsoft.Extensions.Configuration.IConfiguration configuration, string key)
        => bool.TryParse(configuration[key], out var enabled) && enabled;

    private async Task<string?> ResolveReportModeAsync(string? requestedMode, CancellationToken ct = default)
    {
        if (requestedMode != null) return requestedMode;
        return await _db.HospitalMerchantSettings.AsNoTracking()
            .Where(x => x.HospitalId == HospitalId && x.Provider == "Cashfree")
            .Select(x => x.Mode).SingleOrDefaultAsync(ct);
    }

    [HttpGet("settlements")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetSettlements([FromQuery] string? mode = null,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        mode = await ResolveReportModeAsync(mode, ct);
        if (mode is not ("Test" or "Live") || page is < 1 or > 100000 || pageSize is < 1 or > 100)
            return BadRequest();
        var query = _db.HospitalGatewaySettlements.AsNoTracking().Where(x =>
            x.HospitalId == HospitalId && x.Mode == mode && x.Provider == "Cashfree");
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.SettledAt).ThenByDescending(x => x.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(x => new {
                x.Id,
                x.SettlementId,
                x.Status,
                x.Amount,
                x.Currency,
                x.FeeAmount,
                x.TaxAmount,
                x.Utr,
                x.SettledAt,
                x.ReconciliationStatus,
                x.RequiresManualReview,
                x.MatchedPaymentCount,
                x.MatchedRefundCount,
                x.UnmatchedTransactionCount,
                x.SettlementDifference
            }).ToListAsync(ct);
        return Ok(new { mode, isSandbox = mode == "Test", page, pageSize, total, settlements = rows });
    }

    // Retain the old route, but never trust imported client financial figures.
    [HttpPost("settlements/reconcile")]
    [Authorize(Roles = "Admin")]
    public Task<IActionResult> ReconcileSettlements([FromBody] SettlementImportDto dto,
        [FromQuery] long? settlementRecordId,
        [FromServices] HospitalSettlementReconciliationService service,
        [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration,
        CancellationToken ct)
        => ReconcileSettlementRecord(settlementRecordId ?? 0, service, configuration, ct);

    [HttpPost("settlements/{settlementRecordId:long}/reconcile")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ReconcileSettlementRecord(long settlementRecordId,
        [FromServices] HospitalSettlementReconciliationService service,
        [FromServices] Microsoft.Extensions.Configuration.IConfiguration configuration,
        CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (HospitalId <= 0 || !User.IsInRole("Admin")) return Forbid();
        if (settlementRecordId <= 0) return BadRequest(new { message = "Local settlement record ID required." });
        if (!SettlementFlag(configuration, "Payments:HospitalSettlementReconciliation:CashfreeEvidenceVerified"))
            return StatusCode(503, new { status = "IntegrationPending", message = "Settlement reconciliation is disabled." });
        var row = await _db.HospitalGatewaySettlements.AsNoTracking().SingleOrDefaultAsync(x =>
            x.Id == settlementRecordId && x.HospitalId == HospitalId && x.Provider == "Cashfree", ct);
        if (row == null) return NotFound();
        if (row.CashfreeCredentialId is null or <= 0 || row.RequiresManualReview)
            return Conflict(new { status = "ReviewRequired", message = "Settlement merchant mapping or review is unresolved." });
        try
        {
            var result = await service.ReconcileAsync(HospitalId, settlementRecordId, ct);
            return result.Status == "Matched" ? Ok(result) : Conflict(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (KeyNotFoundException) { return NotFound(); }
        catch (InvalidOperationException)
        {
            _db.ChangeTracker.Clear();
            return Conflict(new { status = "ReviewRequired", message = "Settlement evidence or eligibility could not be confirmed." });
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning("Settlement reconciliation failed. HospitalId={HospitalId}, ErrorType={ErrorType}",
                HospitalId, ex.GetType().Name);
            return StatusCode(502, new { status = "ReviewRequired", message = "Reconciliation outcome unavailable; check existing record." });
        }
    }

    [HttpGet("disputes")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetDisputes([FromQuery] string? status)
    {
        if (HospitalId <= 0) return Forbid();
        Response.Headers["Cache-Control"] = "no-store";
        if (status?.Length > 40) return BadRequest(new { message = "Invalid dispute status." });
        var query = _db.HospitalPaymentDisputes
            .AsNoTracking()
            .Where(x => x.HospitalId == HospitalId);

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(x => x.Status == status);

        var rows = await query
            .OrderByDescending(x => x.CreatedAt)
            .Take(500)
            .Select(x => new
            {
                x.Id,
                x.GatewayDisputeId,
                x.GatewayPaymentId,
                x.Amount,
                x.Currency,
                x.Reason,
                x.Status,
                x.EvidenceDueBy,
                x.EvidenceDocumentIdsJson,
                x.CreatedAt,
                x.UpdatedAt,
                x.ClosedAt
            })
            .ToListAsync();

        return Ok(new
        {
            hospitalId = HospitalId,
            disputes = rows
        });
    }

    [HttpGet("reports/revenue")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> HospitalRevenue(
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] string? mode = null)
    {
        if (HospitalId <= 0)
            return Forbid();

        mode = await ResolveReportModeAsync(mode, HttpContext.RequestAborted);
        if (mode is not ("Test" or "Live" or "All"))
            return BadRequest(new { message = "Configure a merchant or supply mode Test, Live or All." });

        var start = (from ?? DateTime.UtcNow.Date.AddDays(-30)).Date;
        var lastDay = (to ?? DateTime.UtcNow.Date).Date;
        if (lastDay == DateTime.MaxValue.Date) return BadRequest(new { message = "Invalid end date." });
        var end = lastDay.AddDays(1);

        if (end <= start || (end - start).TotalDays > 366)
        {
            return BadRequest(new
            {
                message = "Invalid date range; maximum is 366 days."
            });
        }

        var txs = _db.HospitalPaymentTransactions
            .AsNoTracking()
            .Where(x => x.HospitalId == HospitalId
                && x.Status == "Captured"
                && x.CapturedAt >= start
                && x.CapturedAt < end
                && (mode == "All" || x.Mode == mode));

        var gross = await txs.SumAsync(x => (decimal?)x.Amount) ?? 0m;

        var refundsQuery = _db.HospitalPaymentRefunds
            .AsNoTracking()
            .Where(x => x.HospitalId == HospitalId
                && x.CompletedAt >= start
                && x.CompletedAt < end
                && (x.Status == "processed" || x.Status == "SUCCESS"));

        if (mode != "All")
            refundsQuery = refundsQuery.Where(x => x.Transaction.Mode == mode);

        var refunds = await refundsQuery.SumAsync(x => (decimal?)x.Amount) ?? 0m;

        var settlementQuery = _db.HospitalSettlementRecords
            .AsNoTracking()
            .Where(x => x.HospitalId == HospitalId
                && x.SettledAt >= start
                && x.SettledAt < end);

        if (mode != "All")
            settlementQuery = settlementQuery.Where(x => x.Transaction.Mode == mode);

        var settlements = await settlementQuery.SumAsync(x => (decimal?)x.NetAmount) ?? 0m;
        var settlementGross = await settlementQuery.SumAsync(x => (decimal?)x.GrossAmount) ?? 0m;
        var settlementFees = await settlementQuery.SumAsync(x => (decimal?)x.FeeAmount) ?? 0m;
        var settlementTax = await settlementQuery.SumAsync(x => (decimal?)x.TaxAmount) ?? 0m;

        var manual = await _db.BillingPaymentTransactions
            .AsNoTracking()
            .Where(x => x.HospitalId == HospitalId
                && x.PaymentMethod != "Razorpay" && x.PaymentMethod != "Cashfree"
                && x.Status == "Paid"
                && x.PaidAt >= start
                && x.PaidAt < end)
            .SumAsync(x => (decimal?)x.Amount) ?? 0m;

        var pending = await _db.HospitalPaymentOrders
            .AsNoTracking()
            .Where(x => x.HospitalId == HospitalId
                && x.CreatedAt >= start
                && x.CreatedAt < end
                && (x.Status == "Creating" || x.Status == "Pending" || x.Status == "QrInitiating" || x.Status == "QrIssued")
                && (mode == "All" || x.Mode == mode))
            .CountAsync();

        var disputeQuery = _db.HospitalPaymentDisputes
            .AsNoTracking()
            .Where(x => x.HospitalId == HospitalId
                && x.CreatedAt >= start
                && x.CreatedAt < end
                && (mode == "All" || x.Transaction.Mode == mode));

        var openDisputes = await disputeQuery.CountAsync(
            x => x.Status != "Won"
                && x.Status != "Lost"
                && x.Status != "Closed");

        var lostDisputeQuery = _db.HospitalPaymentDisputes
            .AsNoTracking()
            .Where(x => x.HospitalId == HospitalId
                && x.Status == "Lost"
                && x.ClosedAt >= start
                && x.ClosedAt < end
                && (mode == "All" || x.Transaction.Mode == mode));

        var lostDisputeAmount =
            await lostDisputeQuery.SumAsync(x => (decimal?)x.Amount) ?? 0m;

        var payoutQuery = _db.HospitalGatewaySettlements
            .AsNoTracking()
            .Where(x => x.HospitalId == HospitalId
                && x.SettledAt >= start
                && x.SettledAt < end
                && x.Status == "processed");

        if (mode != "All")
            payoutQuery = payoutQuery.Where(x => x.Mode == mode);

        var providerSettlementPayouts =
            await payoutQuery.SumAsync(x => (decimal?)x.Amount) ?? 0m;

        var providerSettlementFees =
            await payoutQuery.SumAsync(x => (decimal?)x.FeeAmount) ?? 0m;

        var providerSettlementTax =
            await payoutQuery.SumAsync(x => (decimal?)x.TaxAmount) ?? 0m;

        return Ok(new
        {
            hospitalId = HospitalId,
            mode,
            from = start,
            to = end.AddDays(-1),
            isSandbox = mode == "Test",
            includesMixedGatewayModes = mode == "All",
            manualCollectionsHaveGatewayMode = false,
            gatewayGrossCollections = gross,
            manualCollections = manual,
            refunds,
            netCollections = gross + manual - refunds - lostDisputeAmount,
            settledGrossAmount = settlementGross,
            providerFees = settlementFees,
            providerFeeTax = settlementTax,
            settledNetAmount = settlements,
            unsettledGatewayAmount = gross - settlementGross,
            providerSettlementPayouts,
            providerSettlementFees,
            providerSettlementTax,
            openDisputes,
            lostDisputeAmount,
            note = "Includes historical gateway transactions. Manual collections have no gateway mode; unsettledGatewayAmount is a period comparison, not a verified outstanding payout.",
            pendingOrders = pending
        });
    }

    // ============================================================
    // HOSPITAL ADMIN - BRANCH-WISE COLLECTIONS
    // Cashfree checkout + QR + cash + other manual payments.
    // Read-only. The existing hospital-wide report is unchanged.
    // ============================================================
    [HttpGet("reports/revenue/branches")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetBranchWiseRevenue(
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] string? mode = null,
        CancellationToken cancellationToken = default)
    {
        if (HospitalId <= 0) return Forbid();
        mode = await ResolveReportModeAsync(mode, HttpContext.RequestAborted);
        if (mode is not ("Test" or "Live" or "All"))
            return BadRequest(new { message = "Configure a merchant or supply mode Test, Live or All." });

        // UTC calendar dates; both endpoints are inclusive.
        var start = (from ?? DateTime.UtcNow.Date.AddDays(-30)).Date;
        var lastDay = (to ?? DateTime.UtcNow.Date).Date;
        if (lastDay == DateTime.MaxValue.Date || lastDay < start || (lastDay - start).TotalDays >= 366)
            return BadRequest(new { message = "Invalid date range (maximum 366 days)." });

        var endExclusive = lastDay.AddDays(1);
        var hospitalId = HospitalId;

        var branches = await _db.Branches.AsNoTracking()
            .Where(x => x.HospitalId == hospitalId)
            .Select(x => new { x.Id, x.Name, x.IsActive })
            .ToListAsync(cancellationToken);

        // Count gateway payments only from its captured gateway ledger, not again
        // from BillingPaymentTransactions.
        var gatewayRows = await (
            from payment in _db.HospitalPaymentTransactions.AsNoTracking()
            join bill in _db.Billings.AsNoTracking()
                on payment.BillingId equals bill.Id
            where payment.HospitalId == hospitalId
                && bill.HospitalId == hospitalId
                && payment.Status == "Captured"
                && payment.CapturedAt >= start
                && payment.CapturedAt < endExclusive
                && (mode == "All" || payment.Mode == mode)
            group payment by bill.BranchId into g
            select new
            {
                BranchId = g.Key,
                Amount = g.Sum(x => x.Amount),
                Count = g.Count()
            }).ToListAsync(cancellationToken);

        // Manual collections have no gateway mode. They are included
        // for Test, Live and All, as in the existing hospital report.
        var manualRows = await (
            from payment in _db.BillingPaymentTransactions.AsNoTracking()
            join bill in _db.Billings.AsNoTracking()
                on payment.BillingId equals bill.Id
            where payment.HospitalId == hospitalId
                && bill.HospitalId == hospitalId
                && payment.PaymentMethod != "Razorpay" && payment.PaymentMethod != "Cashfree"
                && payment.Status == "Paid"
                && payment.PaidAt >= start
                && payment.PaidAt < endExclusive
            group payment by new { bill.BranchId, payment.PaymentMethod } into g
            select new
            {
                g.Key.BranchId,
                g.Key.PaymentMethod,
                Amount = g.Sum(x => x.Amount),
                Count = g.Count()
            }).ToListAsync(cancellationToken);

        // Refunds and disputes belong to the original payment's bill.
        var refundRows = await (
            from refund in _db.HospitalPaymentRefunds.AsNoTracking()
            join payment in _db.HospitalPaymentTransactions.AsNoTracking()
                on refund.HospitalPaymentTransactionId equals payment.Id
            join bill in _db.Billings.AsNoTracking()
                on payment.BillingId equals bill.Id
            where refund.HospitalId == hospitalId
                && payment.HospitalId == hospitalId
                && bill.HospitalId == hospitalId
                && (refund.Status == "processed" || refund.Status == "SUCCESS")
                && refund.CompletedAt >= start
                && refund.CompletedAt < endExclusive
                && (mode == "All" || payment.Mode == mode)
            group refund by bill.BranchId into g
            select new { BranchId = g.Key, Amount = g.Sum(x => x.Amount) }
        ).ToListAsync(cancellationToken);

        var disputeRows = await (
            from dispute in _db.HospitalPaymentDisputes.AsNoTracking()
            join payment in _db.HospitalPaymentTransactions.AsNoTracking()
                on dispute.HospitalPaymentTransactionId equals payment.Id
            join bill in _db.Billings.AsNoTracking()
                on payment.BillingId equals bill.Id
            where dispute.HospitalId == hospitalId
                && payment.HospitalId == hospitalId
                && bill.HospitalId == hospitalId
                && dispute.Status == "Lost"
                && dispute.ClosedAt >= start
                && dispute.ClosedAt < endExclusive
                && (mode == "All" || payment.Mode == mode)
            group dispute by bill.BranchId into g
            select new { BranchId = g.Key, Amount = g.Sum(x => x.Amount) }
        ).ToListAsync(cancellationToken);

        // Nullable branch IDs are supported: do not use a dictionary with
        // a null key (unassigned bills are valid historical records).
        decimal GatewayFor(int? id) => gatewayRows
            .Where(x => x.BranchId == id).Sum(x => x.Amount);
        decimal ManualFor(int? id) => manualRows
            .Where(x => x.BranchId == id).Sum(x => x.Amount);
        decimal RefundFor(int? id) => refundRows
            .Where(x => x.BranchId == id).Sum(x => x.Amount);
        decimal DisputeFor(int? id) => disputeRows
            .Where(x => x.BranchId == id).Sum(x => x.Amount);

        var branchResults = branches.OrderBy(x => x.Name).Select(branch =>
        {
            int? branchId = branch.Id;
            var cashfree = GatewayFor(branchId);
            var other = ManualFor(branchId);
            var refunded = RefundFor(branchId);
            var lost = DisputeFor(branchId);
            return new
            {
                branchId = branch.Id,
                branchName = branch.Name,
                isActive = branch.IsActive,
                cashfreeCollections = cashfree,
                manualCollections = other,
                grossCollections = cashfree + other,
                refunds = refunded,
                lostDisputeAmount = lost,
                netCollections = cashfree + other - refunded - lost,
                manualPaymentMethods = manualRows
                    .Where(x => x.BranchId == branchId)
                    .OrderBy(x => x.PaymentMethod)
                    .Select(x => new
                    {
                        paymentMethod = x.PaymentMethod,
                        amount = x.Amount,
                        transactionCount = x.Count
                    }).ToList()
            };
        }).ToList();

        var knownIds = branches.Select(x => (int?)x.Id).Where(x => x.HasValue)
            .Select(x => x!.Value).ToHashSet();
        var unknownIds = gatewayRows.Select(x => x.BranchId)
            .Concat(manualRows.Select(x => x.BranchId))
            .Concat(refundRows.Select(x => x.BranchId))
            .Concat(disputeRows.Select(x => x.BranchId))
            .Distinct()
            .Where(x => !x.HasValue || !knownIds.Contains(x.Value))
            .ToList();

        var unknownGateway = unknownIds.Sum(x => GatewayFor(x));
        var unknownManual = unknownIds.Sum(x => ManualFor(x));
        var unknownRefunds = unknownIds.Sum(x => RefundFor(x));
        var unknownDisputes = unknownIds.Sum(x => DisputeFor(x));

        var totalGateway = gatewayRows.Sum(x => x.Amount);
        var totalManual = manualRows.Sum(x => x.Amount);
        var totalRefunds = refundRows.Sum(x => x.Amount);
        var totalDisputes = disputeRows.Sum(x => x.Amount);

        return Ok(new
        {
            hospitalId,
            mode,
            from = start,
            to = lastDay,
            isSandbox = mode == "Test",
            includesMixedGatewayModes = mode == "All",
            manualCollectionsHaveGatewayMode = false,
            totalBranches = branches.Count,
            summary = new
            {
                cashfreeCollections = totalGateway,
                manualCollections = totalManual,
                grossCollections = totalGateway + totalManual,
                refunds = totalRefunds,
                lostDisputeAmount = totalDisputes,
                netCollections = totalGateway + totalManual - totalRefunds - totalDisputes
            },
            branches = branchResults,
            unassigned = new
            {
                branchIds = unknownIds,
                cashfreeCollections = unknownGateway,
                manualCollections = unknownManual,
                refunds = unknownRefunds,
                lostDisputeAmount = unknownDisputes,
                netCollections = unknownGateway + unknownManual - unknownRefunds - unknownDisputes
            },
            notes = new[]
            {
                "Amounts represent collections, not bank settlements or profit. Legacy gateway records are included; cashfreeCollections is a legacy response field name.",
                "Dates use UTC; manual collections are included for all gateway modes.",
                "Review refunds and lost disputes affecting the same funds before accounting reconciliation."
            }
        });
    }
}
