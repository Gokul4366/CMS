using System;
using System.Security.Claims;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Authorization;
using AuthDemo.Data;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace AuthDemo.Controllers;

// =====================================================
// CASHFREE - HOSPITAL DYNAMIC UPI QR PAYMENTS
//
// Supports:
// 1. Amount-based dynamic QR generation.
// 2. Full and partial invoice payments.
// 3. Hospital-specific merchant credentials.
// 4. Branch merchant inheritance.
// 5. Stable idempotency keys.
// 6. Existing payment order reservations.
// 7. Historical QR records.
//
// QR generation does not confirm a payment.
// Payment allocation requires independent verification.
// =====================================================

[ApiController]
[Route("api/hospital-payments/qrs")]
[Authorize(Roles = "Receptionist,Admin,Pharmacist")]
[RequirePermission("Billing")]
public sealed class HospitalPaymentQrsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly PaymentMerchantRouter _router;
    private readonly HospitalPaymentOrderService _orders;

    public HospitalPaymentQrsController(
        AppDbContext db,
        PaymentMerchantRouter router,
        HospitalPaymentOrderService orders)
    {
        _db = db;
        _router = router;
        _orders = orders;
    }

    // =====================================================
    // REQUEST MODEL
    // =====================================================

    public sealed class CreateQrRequest
    {
        public int BillingId { get; set; }

        public decimal Amount { get; set; }

        public string? IdempotencyKey { get; set; }

        public string? DesktopBrowser { get; set; }

        public string? DesktopOs { get; set; }
    }

    // =====================================================
    // AUTHENTICATED HOSPITAL AND BRANCH
    // =====================================================

    private int HospitalId =>
        int.TryParse(
            User.FindFirstValue("HospitalId"),
            out var id)
            ? id : 0;

    private int? BranchId =>
        int.TryParse(
            User.FindFirstValue("BranchId"),
            out var id)
            ? id : null;

    // =====================================================
    // BILLING ACCESS VALIDATION
    // =====================================================

    private bool CanAccess(Billing bill) =>
        bill.HospitalId == HospitalId &&

        (
            User.IsInRole("Admin") ||

            (
                BranchId.HasValue &&
                BranchId.Value > 0 &&
                BranchId == bill.BranchId
            )
        ) &&

        (
            !User.IsInRole("Pharmacist") ||

            string.Equals(
                bill.BillingType,
                "Pharmacy",
                StringComparison.OrdinalIgnoreCase)
        );

    // =====================================================
    // POST - GENERATE DYNAMIC CASHFREE QR
    //
    // POST /api/hospital-payments/qrs
    //
    // Creates an amount-specific Cashfree payment order
    // and requests a dynamic UPI QR.
    //
    // The order service owns:
    // - Invoice balance reservation.
    // - Merchant credential pinning.
    // - Gateway order creation.
    // - QR initiation.
    // - Duplicate payment protection.
    // =====================================================

    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] CreateQrRequest request,
        CancellationToken ct)
    {
        // Payment session and QR responses must not
        // be stored in intermediary HTTP caches.

        Response.Headers["Cache-Control"] = "no-store";

        // =================================================
        // VALIDATE HOSPITAL
        // =================================================

        if (HospitalId <= 0)
            return Forbid();

        // =================================================
        // VALIDATE PAYMENT REQUEST
        // =================================================

        if (request == null ||
            request.BillingId <= 0 ||
            request.Amount <= 0m ||
            decimal.Round(request.Amount, 2) !=
                request.Amount)
        {
            return BadRequest(new
            {
                message =
                    "Provide a valid invoice and positive " +
                    "amount with at most two decimals."
            });
        }

        // =================================================
        // VALIDATE IDEMPOTENCY HEADER
        // =================================================

        var header =
            Request.Headers["Idempotency-Key"];

        if (header.Count > 1)
        {
            return BadRequest(new
            {
                message =
                    "Only one Idempotency-Key is allowed."
            });
        }

        var headerKey = header.ToString();

        if (!string.IsNullOrEmpty(headerKey) &&
            !string.IsNullOrEmpty(
                request.IdempotencyKey) &&

            !string.Equals(
                headerKey,
                request.IdempotencyKey,
                StringComparison.Ordinal))
        {
            return BadRequest(new
            {
                message =
                    "Conflicting idempotency keys."
            });
        }

        var key = string.IsNullOrEmpty(headerKey)
            ? request.IdempotencyKey
            : headerKey;

        if (string.IsNullOrWhiteSpace(key) ||
            key.Length > 100 ||
            key != key.Trim())
        {
            return BadRequest(new
            {
                message =
                    "A stable Idempotency-Key of at most " +
                    "100 characters is required. Reuse it " +
                    "when retrying the same payment."
            });
        }

        foreach (var character in key)
        {
            var valid =
                (character >= 'a' && character <= 'z') ||
                (character >= 'A' && character <= 'Z') ||
                (character >= '0' && character <= '9') ||
                character == '-' ||
                character == '_';

            if (!valid)
            {
                return BadRequest(new
                {
                    message =
                        "IdempotencyKey may contain only " +
                        "letters, numbers, hyphens and underscores."
                });
            }
        }

        // =================================================
        // OPTIONAL CLIENT ENVIRONMENT METADATA
        //
        // Dynamic UPI QR is rendered via Cashfree Elements
        // SDK (upiQr), so desktop browser/OS metadata is optional.
        // =================================================

        var desktopBrowser =
            request.DesktopBrowser?.Trim();

        var desktopOs =
            request.DesktopOs?.Trim();

        if ((!string.IsNullOrWhiteSpace(desktopBrowser) && desktopBrowser.Length > 100) ||
            (!string.IsNullOrWhiteSpace(desktopOs) && desktopOs.Length > 100))
        {
            return BadRequest(new
            {
                message =
                    "Desktop browser and OS metadata cannot exceed 100 characters."
            });
        }

        // =================================================
        // LOAD HOSPITAL INVOICE
        // =================================================

        var bill = await _db.Billings
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x =>
                    x.Id == request.BillingId &&
                    x.HospitalId == HospitalId,
                ct);

        if (bill == null)
        {
            return NotFound(new
            {
                message = "Invoice not found."
            });
        }

        // =================================================
        // VALIDATE BRANCH AND ROLE ACCESS
        // =================================================

        if (!CanAccess(bill))
            return Forbid();

        // =================================================
        // VALIDATE INVOICE AMOUNT
        // =================================================

        if (bill.TotalAmount <= 0m ||
            decimal.Round(bill.TotalAmount, 2) !=
                bill.TotalAmount)
        {
            return Conflict(new
            {
                message =
                    "Invoice has an invalid total amount."
            });
        }

        if (request.Amount > bill.TotalAmount)
        {
            return BadRequest(new
            {
                message =
                    "Payment amount cannot exceed " +
                    "the invoice total.",

                invoiceAmount = bill.TotalAmount
            });
        }

        // =================================================
        // PREVENT NEW PAYMENTS FOR CANCELLED INVOICES
        // =================================================

        if (string.Equals(
                bill.Status,
                "Cancelled",
                StringComparison.OrdinalIgnoreCase) ||

            string.Equals(
                bill.Status,
                "Canceled",
                StringComparison.OrdinalIgnoreCase) ||

            string.Equals(
                bill.Status,
                "Voided",
                StringComparison.OrdinalIgnoreCase))
        {
            return Conflict(new
            {
                message =
                    "Payments are not allowed for " +
                    "cancelled or voided invoices."
            });
        }

        // =================================================
        // VALIDATE HOSPITAL CASHFREE MERCHANT
        //
        // Branches inherit the parent hospital's merchant.
        // The order service independently validates and
        // pins the merchant before contacting Cashfree.
        // =================================================

        if (bill.BranchId is null or <= 0)
        {
            return Conflict(new
            {
                message = "A valid billing branch is required."
            });
        }

        try
        {
            await _router.GetBranchBillingMerchantAsync(
                HospitalId,
                bill.BranchId.Value,
                ct);
        }
        catch (InvalidOperationException)
        {
            return Conflict(new
            {
                message =
                    "A verified Cashfree merchant is " +
                    "required for this hospital and branch."
            });
        }

        ct.ThrowIfCancellationRequested();

        // =================================================
        // GENERATE AMOUNT-BASED DYNAMIC CASHFREE QR
        //
        // IMPORTANT:
        //
        // Do not call the normal CreateAsync method here.
        //
        // CreateDynamicQrAsync creates the Cashfree order
        // and requests the actual UPI QR through the
        // Cashfree gateway service.
        //
        // Do not create a second HospitalPaymentQr record.
        // Do not reserve the invoice amount twice.
        // Do not mark the invoice as paid here.
        //
        // The generated order remains the authoritative
        // payment and reconciliation reference.
        // =================================================

        return await _orders.CreateDynamicQrAsync(
            HospitalId,
            bill,
            request.Amount,
            key,
            desktopBrowser,
            desktopOs,
            ct);
    }

    // =====================================================
    // GET - CHECK NEW CASHFREE QR ORDER STATUS
    //
    // GET /api/hospital-payments/qrs/orders/{localOrderId}
    //
    // Returns local payment state only.
    // Gateway reconciliation and payment allocation
    // are performed by the existing verified payment flow.
    // =====================================================

    [HttpGet("orders/{localOrderId}")]
    public async Task<IActionResult> GetOrderStatus(
        string localOrderId,
        CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache";
        Response.Headers["Pragma"] = "no-cache";

        if (HospitalId <= 0)
            return Forbid();

        if (string.IsNullOrWhiteSpace(localOrderId) ||
            !Guid.TryParseExact(
                localOrderId,
                "N",
                out _))
        {
            return BadRequest(new
            {
                message =
                    "Invalid local payment order ID."
            });
        }

        // =================================================
        // LOAD CASHFREE PAYMENT ORDER
        // =================================================

        var order = await _db.HospitalPaymentOrders
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x =>
                    x.HospitalId == HospitalId &&
                    x.LocalOrderId == localOrderId,
                ct);

        if (order == null)
        {
            return NotFound(new
            {
                message =
                    "Payment order not found."
            });
        }

        // =================================================
        // VALIDATE ASSOCIATED INVOICE
        // =================================================

        var bill = await _db.Billings
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x =>
                    x.Id == order.BillingId &&
                    x.HospitalId == HospitalId,
                ct);

        if (bill == null ||
            !CanAccess(bill) ||
            order.BranchId != bill.BranchId ||
            order.PatientId != bill.PatientId)
        {
            return Forbid();
        }

        // =================================================
        // VALIDATE CASHFREE PAYMENT IDENTITY
        // =================================================

        if (order.CashfreeCredentialId is null or <= 0 ||
            order.Mode is not ("Test" or "Live") ||
            order.Currency != "INR")
        {
            return Conflict(new
            {
                message =
                    "Payment order requires merchant " +
                    "or payment identity reconciliation."
            });
        }

        // =================================================
        // CHECK LOCAL PAYMENT EXPIRY
        //
        // Local expiry is informational.
        // It is not proof that Cashfree has closed
        // the payment or released the reservation.
        // =================================================

        var isExpired =
            order.ExpiresAt.HasValue &&
            order.ExpiresAt.Value <= DateTime.UtcNow;

        var isCaptured = order.Status == "Captured";

        // =================================================
        // CHECK COMPLETED FINANCIAL ALLOCATION
        // =================================================

        var matchingAllocations = 0;

        if (isCaptured && ValidGatewayId(order.GatewayPaymentId) &&
            ValidGatewayId(order.GatewayOrderId))
        {
            matchingAllocations =
                await _db.HospitalPaymentTransactions
                    .AsNoTracking()
                    .CountAsync(
                        x =>
                            x.HospitalId == HospitalId &&
                            x.BillingId == order.BillingId &&
                            x.HospitalPaymentOrderId ==
                                order.Id &&
                            x.HospitalPaymentQrId == null &&
                            x.PaymentSource == "Order" &&
                            x.GatewayPaymentId ==
                                order.GatewayPaymentId &&
                            x.GatewayOrderId ==
                                order.GatewayOrderId &&
                            x.Mode == order.Mode &&
                            x.Amount == order.Amount &&
                            x.Status == "Captured" &&

                            _db.BillingPaymentTransactions.Any(
                                ledger =>
                                    ledger.Id ==
                                        x.BillingPaymentTransactionId &&
                                    ledger.HospitalId ==
                                        HospitalId &&
                                    ledger.BranchId ==
                                        order.BranchId &&
                                    ledger.BillingId ==
                                        order.BillingId &&
                                    ledger.Amount ==
                                        order.Amount &&
                                    ledger.PaymentMethod ==
                                        "Cashfree" &&
                                    ledger.ReferenceNumber ==
                                        order.GatewayPaymentId &&
                                    ledger.Status == "Paid"),
                        ct);
        }

        var paymentConfirmed =
            isCaptured && matchingAllocations == 1 &&
            await _db.HospitalPaymentTransactions.AsNoTracking().CountAsync(
                x => x.Mode == order.Mode && x.GatewayPaymentId == order.GatewayPaymentId, ct) == 1 &&
            await _db.BillingPaymentTransactions.AsNoTracking().CountAsync(
                x => x.PaymentMethod == "Cashfree" && x.ReferenceNumber == order.GatewayPaymentId, ct) == 1;

        var requiresReview =
            order.Status == "ReviewRequired" ||
            (isCaptured && !paymentConfirmed);

        var displayStatus = requiresReview
            ? "ReviewRequired"
            : order.Status;

        var isTerminationPending = displayStatus == "TerminationRequested";
        var isCancelled = displayStatus == "Cancelled";
        var (availability, _) = isCancelled
            ? await _orders.GetInvoiceAvailabilityAsync(HospitalId, bill, ct)
            : (null, null);
        var envAllowed = PaymentModePolicy.IsFinancialEnvironmentAllowed(null, _db, order.Mode);
        var canResumePayment = !paymentConfirmed && displayStatus == "Pending" &&
            !isExpired && !string.IsNullOrWhiteSpace(order.PaymentSessionId) && envAllowed;
        var canCancelOrder = !paymentConfirmed && !isCancelled && !isTerminationPending && !requiresReview &&
            displayStatus is "Creating" or "Pending" or "QrInitiating" or "QrIssued" or "Expired" or "Failed";
        var canVerify = !paymentConfirmed && !isCancelled;

        // =================================================
        // RETURN LOCAL PAYMENT STATUS
        // =================================================

        return Ok(new
        {
            order.LocalOrderId,

            gatewayOrderId =
                order.GatewayOrderId,

            gatewayPaymentId =
                order.GatewayPaymentId,

            order.BillingId,

            order.Amount,

            order.Currency,

            status = displayStatus,

            order.Mode,

            expiresAt = order.ExpiresAt,

            isExpired,
            orderExpiresAtUtc = order.ExpiresAt,
            qrExpiryKnown = false,
            canRequestReplacementQr = availability?.CanRetryPayment ?? false,
            reservationReleased = isCancelled,
            reservationReleaseConfirmed = isCancelled,
            recoveryRequired = !paymentConfirmed && !isCancelled && (isExpired || requiresReview || isTerminationPending),
            terminationRequested = isTerminationPending,
            requiresReconciliation = requiresReview || isTerminationPending,
            canCancelOrder,
            canVerify,
            canResumePayment,
            canRetryPayment = availability?.CanRetryPayment ?? false,
            availableAmount = availability?.AvailableAmount,
            reservedAmount = availability?.ReservedAmount,
            outstandingAmount = availability?.OutstandingAmount,

            paymentConfirmed,

            requiresManualReview =
                requiresReview,

            paidAt = order.PaidAt,

            billingStatus = bill.Status,

            paymentMode = bill.PaymentMode,

            message = paymentConfirmed
                ? "Payment verified and allocated."
                : isCancelled
                    ? "Order cancelled and reservation released."
                    : isTerminationPending
                        ? "Waiting for Cashfree cancellation confirmation."
                        : requiresReview
                            ? "Payment requires reconciliation."
                            : isExpired
                                ? "Local expiry reached. Check gateway " +
                                  "status before requesting another QR."
                                : "Awaiting verified payment confirmation."
        });
    }

    private static bool ValidGatewayId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id.Length <= 150 && id == id.Trim();

    // Recovery is explicit, never a side effect of GET or local expiry.
    // Expired orders can still have a successful payment. Never release a
    // reservation or generate a second QR based only on a local timestamp.
    [HttpPost("orders/{localOrderId}/reconcile")]
    public async Task<IActionResult> ReconcileQrOrder(
        string localOrderId,
        [FromServices] HospitalCashfreeGatewayService gateway,
        [FromServices] HospitalPaymentAllocationService allocator,
        [FromServices] ILogger<HospitalPaymentQrsController> logger,
        [FromQuery] bool waitForPayment = false,
        CancellationToken ct = default)
    {
        Response.Headers["Cache-Control"] = "no-store, no-cache";
        Response.Headers["Pragma"] = "no-cache";
        if (HospitalId <= 0) return Forbid();
        if (!Guid.TryParseExact(localOrderId, "N", out _))
            return BadRequest(new { message = "Invalid local payment order ID." });

        var order = await _db.HospitalPaymentOrders.AsNoTracking().SingleOrDefaultAsync(
            x => x.HospitalId == HospitalId && x.LocalOrderId == localOrderId, ct);
        if (order == null) return NotFound();
        var bill = await _db.Billings.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == order.BillingId && x.HospitalId == HospitalId, ct);
        if (bill == null || !CanAccess(bill) || bill.BranchId != order.BranchId ||
            bill.PatientId != order.PatientId) return Forbid();
        if (order.CashfreeCredentialId is null or <= 0 || !ValidGatewayId(order.GatewayOrderId) ||
            order.Mode is not ("Test" or "Live") || order.Currency != "INR" ||
            order.Amount <= 0m || decimal.Round(order.Amount, 2) != order.Amount)
        {
            return Conflict(new
            {
                localOrderId,
                status = "ReviewRequired",
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = false,
                canResumePayment = false,
                canRetryPayment = false,
                reservationReleased = false,
                paymentConfirmed = false,
                message = "Invalid original Cashfree order mapping."
            });
        }
        if (await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == order.Id, ct))
        {
            return Conflict(new
            {
                localOrderId,
                status = "ReviewRequired",
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = false,
                canResumePayment = false,
                canRetryPayment = false,
                reservationReleased = false,
                paymentConfirmed = false,
                message = "Use payment link reconciliation."
            });
        }
        if (order.Status is "Captured" or "Cancelled")
            return await GetOrderStatus(localOrderId, ct);
        if (order.Status is not ("Creating" or "Pending" or "QrInitiating" or "QrIssued" or "Expired" or "Failed" or "TerminationRequested"))
        {
            return Conflict(new
            {
                localOrderId,
                status = "ReviewRequired",
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = false,
                canResumePayment = false,
                canRetryPayment = false,
                reservationReleased = false,
                paymentConfirmed = false,
                message = "Order state is not eligible for recovery."
            });
        }

        _ = gateway;
        _ = allocator;
        _ = logger;
        return await _orders.ReconcileOrderAsync(HospitalId, bill, order, isQr: true, waitForPayment, ct);
    }

    // =====================================================
    // GET - HISTORICAL QR RECORD
    //
    // GET /api/hospital-payments/qrs/{id}
    //
    // Existing standalone QR records are retained for
    // financial history and audit purposes.
    //
    // Historical QR codes must not initiate new payments.
    // =====================================================

    [HttpGet("{id:long}")]
    public async Task<IActionResult> Get(
        long id,
        CancellationToken ct)
    {
        Response.Headers["Cache-Control"] = "no-store";

        if (HospitalId <= 0)
            return Forbid();

        if (id <= 0)
        {
            return BadRequest(new
            {
                message = "Invalid QR record ID."
            });
        }

        // =================================================
        // LOAD HISTORICAL QR
        // =================================================

        var qr = await _db.HospitalPaymentQrs
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x =>
                    x.Id == id &&
                    x.HospitalId == HospitalId,
                ct);

        if (qr == null)
            return NotFound();

        // =================================================
        // VALIDATE ASSOCIATED BILLING RECORD
        // =================================================

        var bill = await _db.Billings
            .AsNoTracking()
            .SingleOrDefaultAsync(
                x =>
                    x.Id == qr.BillingId &&
                    x.HospitalId == HospitalId,
                ct);

        if (bill == null ||
            !CanAccess(bill) ||
            qr.BranchId != bill.BranchId)
        {
            return Forbid();
        }

        // =================================================
        // RETURN HISTORICAL QR DETAILS
        //
        // Never return an old payable QR image.
        // Never associate current merchant credentials
        // with a historical payment attempt.
        // =================================================

        return Ok(new
        {
            qr.Id,

            qr.LocalReference,

            qr.BillingId,

            qr.Amount,

            qr.Currency,

            qr.GatewayQrId,

            imageUrl = (string?)null,

            qr.Status,

            qr.ExpiresAtUtc,

            qr.PaidAtUtc,

            mode = qr.Mode,

            historical = true,

            canPay = false,

            merchantDetails = (object?)null,

            paymentDetails = new
            {
                invoiceId = bill.Id,

                billingType = bill.BillingType,

                amount = qr.Amount,

                currency = qr.Currency,

                purpose = "Hospital invoice payment"
            },

            message =
                "Historical QR record. Do not use " +
                "it to initiate a new payment."
        });
    }
}