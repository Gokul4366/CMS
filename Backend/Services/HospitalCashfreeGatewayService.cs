using System;
using System.Linq;
using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Data;
using AuthDemo.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace AuthDemo.Services;

// Hospital PG transport. Callers must authorize the hospital scope and persist
// order/refund IDs and idempotency keys before sending remote mutations.
public sealed class HospitalCashfreeGatewayService
{
    private const string ApiVersion = "2023-08-01";
    private const string DisputeApiVersion = "2025-01-01";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    private readonly IHttpClientFactory _factory;
    private readonly AppDbContext _db;
    private readonly CashfreeCredentialStore _store;
    private readonly IConfiguration? _configuration;
    private readonly ILogger<HospitalCashfreeGatewayService>? _logger;

    public sealed class CashfreeGatewayException : InvalidOperationException
    {
        public int HttpStatusCode { get; }
        public string Endpoint { get; }
        public string? GatewayCode { get; }
        public string? GatewayType { get; }
        public string? GatewayMessage { get; }
        public string? GatewayRequestId { get; }

        public bool IsClientRejection =>
            HttpStatusCode is >= 400 and < 500 and not 408 and not 429;

        public CashfreeGatewayException(
            int httpStatusCode,
            string endpoint,
            string? gatewayCode,
            string? gatewayType,
            string? gatewayMessage,
            string? gatewayRequestId,
            string message)
            : base(message)
        {
            HttpStatusCode = httpStatusCode;
            Endpoint = endpoint;
            GatewayCode = gatewayCode;
            GatewayType = gatewayType;
            GatewayMessage = gatewayMessage;
            GatewayRequestId = gatewayRequestId;
        }
    }

    public HospitalCashfreeGatewayService(IHttpClientFactory factory,
        AppDbContext db, CashfreeCredentialStore store,
        IConfiguration? configuration = null,
        ILogger<HospitalCashfreeGatewayService>? logger = null)
    {
        _factory = factory;
        _db = db;
        _store = store;
        _configuration = configuration;
        _logger = logger;
    }

    private async Task<CashfreeMerchantCredential> ResolveAsync(int hospitalId,
        string mode, int? credentialId, bool newPayment, CancellationToken ct)
    {
        if (hospitalId <= 0 || !PaymentModePolicy.IsValidMode(mode))
            throw new ArgumentException("Invalid hospital merchant context.");
        var query = _db.CashfreeMerchantCredentials.AsNoTracking().Where(x =>
            x.Provider == CashfreeMerchantCredential.ProviderCashfree &&
            x.MerchantType == CashfreeMerchantCredential.MerchantTypeHospital &&
            x.HospitalId == hospitalId &&
            x.Mode == mode);
        if (newPayment)
        {
            var settings = await _db.HospitalMerchantSettings.AsNoTracking()
                .Where(x => x.HospitalId == hospitalId)
                .Take(2)
                .ToListAsync(ct);
            if (settings.Count > 1)
                throw new InvalidOperationException("Multiple hospital merchant settings exist; reconcile settings.");
            var m = settings.FirstOrDefault();
            if (m == null || m.Provider != "Cashfree" || !m.IsEnabled || !m.IsCredentialVerified || m.Mode != mode)
                throw new InvalidOperationException("Hospital merchant is not enabled for this mode.");
            query = query.Where(x => x.IsActive && x.IsVerified && x.RetiredAt == null);
        }
        else if (credentialId is null or <= 0)
            throw new InvalidOperationException("Original credential ID is required.");
        if (credentialId.HasValue) query = query.Where(x => x.Id == credentialId.Value);
        var credentials = await query.Take(2).ToListAsync(ct);
        if (credentials.Count > 1)
            throw new InvalidOperationException("Multiple matching Cashfree credentials found; reconcile credentials.");
        var c = credentials.FirstOrDefault();
        if (c == null || !c.IsVerified || !c.HasStoredCredentials() ||
            !c.MatchesMerchant("Hospital", hospitalId, mode))
            throw new InvalidOperationException("Matching verified hospital credential not found.");
        if (newPayment && await _db.CashfreeMerchantCredentials.AsNoTracking().AnyAsync(x =>
                x.Provider == CashfreeMerchantCredential.ProviderCashfree &&
                x.MerchantType == CashfreeMerchantCredential.MerchantTypeHospital &&
                x.HospitalId == hospitalId &&
                x.Mode == mode &&
                x.RetiredAt == null &&
                x.Version > c.Version, ct))
            throw new InvalidOperationException("A newer Cashfree credential is awaiting verification.");
        return c;
    }

    private static string? SanitizeGatewayText(string? value, int maxLength = 300)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        var clean = Regex.Replace(value.Trim(), @"\s+", " ");
        clean = Regex.Replace(clean, @"\b(?:session_|cfsk_)[A-Za-z0-9_-]+", "[redacted]", RegexOptions.IgnoreCase);
        return clean.Length > maxLength ? clean[..maxLength] : clean;
    }

    private sealed record GatewayJsonResponse(
        JsonElement Root,
        string RequestId,
        DateTime TimestampUtc,
        string GatewayHost,
        string ApiVersion);

    private static string ReadGatewayRequestId(HttpResponseMessage response, string fallbackRequestId)
    {
        if (response.Headers.TryGetValues("x-request-id", out var reqIds))
        {
            var id = SanitizeGatewayText(reqIds.FirstOrDefault(), 100);
            if (!string.IsNullOrWhiteSpace(id)) return id;
        }
        if (response.Headers.TryGetValues("x-cf-request-id", out var cfReqIds))
        {
            var id = SanitizeGatewayText(cfReqIds.FirstOrDefault(), 100);
            if (!string.IsNullOrWhiteSpace(id)) return id;
        }
        return fallbackRequestId;
    }

    private async Task<JsonElement> SendAsync(CashfreeMerchantCredential c,
        HttpMethod method, string path, object? body, Guid? idempotencyKey,
        CancellationToken ct, string apiVersion = ApiVersion) =>
        (await SendCoreAsync(c, method, path, body, idempotencyKey, ct, apiVersion)).Root;

    private async Task<GatewayJsonResponse> SendCoreAsync(CashfreeMerchantCredential c,
        HttpMethod method, string path, object? body, Guid? idempotencyKey,
        CancellationToken ct, string apiVersion = ApiVersion)
    {
        var baseUrl = PaymentModePolicy.GetGatewayBaseUrl(c.Mode);
        var requestUri = new Uri(new Uri(baseUrl), path);
        using var client = _factory.CreateClient("CashfreePG");
        using var request = new HttpRequestMessage(method, requestUri);
        var clientRequestId = Guid.NewGuid().ToString("N");
        request.Headers.Add("x-api-version", apiVersion);
        request.Headers.TryAddWithoutValidation("x-request-id", clientRequestId);
        if (method == HttpMethod.Get)
        {
            // Gateway polling/reconciliation reads must never return stale proxy or handler responses.
            request.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue
            {
                NoCache = true,
                NoStore = true,
                MustRevalidate = true
            };
            request.Headers.Pragma.ParseAdd("no-cache");
        }
        request.Headers.Add("x-client-id", _store.DecryptAppId(c.EncryptedAppId));
        request.Headers.Add("x-client-secret", _store.DecryptSecretKey(c.EncryptedSecretKey));
        if (idempotencyKey.HasValue) request.Headers.Add("x-idempotency-key", idempotencyKey.Value.ToString());
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body, JsonOptions), Encoding.UTF8, "application/json");
        using var response = await client.SendAsync(request, ct);
        var gatewayRequestId = ReadGatewayRequestId(response, clientRequestId);
        var lookupTimestampUtc = DateTime.UtcNow;
        if (!response.IsSuccessStatusCode)
        {
            string? code = null;
            string? type = null;
            string? msg = null;
            var detail = string.Empty;
            try
            {
                var rawError = await response.Content.ReadAsStringAsync(ct);
                if (!string.IsNullOrWhiteSpace(rawError))
                {
                    using var errDoc = JsonDocument.Parse(rawError);
                    var root = errDoc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        code = root.TryGetProperty("code", out var cEl) && cEl.ValueKind == JsonValueKind.String ? SanitizeGatewayText(cEl.GetString(), 100) : null;
                        type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? SanitizeGatewayText(tEl.GetString(), 100) : null;
                        msg = root.TryGetProperty("message", out var mEl) && mEl.ValueKind == JsonValueKind.String ? SanitizeGatewayText(mEl.GetString(), 300) : null;
                        if (string.IsNullOrWhiteSpace(msg) && root.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String)
                            msg = SanitizeGatewayText(eEl.GetString(), 300);
                    }
                    if (!string.IsNullOrWhiteSpace(code) || !string.IsNullOrWhiteSpace(msg))
                        detail = $" [{code}: {msg}]";
                }
            }
            catch
            {
                // Ignore unparseable gateway error bodies.
            }

            var endpoint = path.Split('?', '#')[0];
            _logger?.LogWarning(
                "Cashfree hospital gateway error. HospitalId={HospitalId}, CredentialId={CredentialId}, Mode={Mode}, GatewayHost={GatewayHost}, ApiVersion={ApiVersion}, Endpoint={Endpoint}, HttpStatus={HttpStatus}, GatewayCode={GatewayCode}, GatewayType={GatewayType}, GatewayMessage={GatewayMessage}, RequestReference={RequestReference}, LookupTimestampUtc={LookupTimestampUtc}",
                c.HospitalId, c.Id, c.Mode, requestUri.Host, apiVersion, endpoint, (int)response.StatusCode, code, type, msg, gatewayRequestId, lookupTimestampUtc);

            throw new CashfreeGatewayException(
                (int)response.StatusCode,
                endpoint,
                code,
                type,
                msg,
                gatewayRequestId,
                $"Cashfree request failed (HTTP {(int)response.StatusCode}){detail}. Reconcile uncertain mutations before retrying.");
        }
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return new GatewayJsonResponse(doc.RootElement.Clone(), gatewayRequestId, lookupTimestampUtc, requestUri.Host, apiVersion);
    }

    private static string Id(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 150 ||
            !System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[A-Za-z0-9_-]+\z"))
            throw new ArgumentException("Invalid gateway ID.");
        return Uri.EscapeDataString(value);
    }
    private static string Text(JsonElement root, string name)
    {
        var v = root.GetProperty(name);
        if (v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())) return v.GetString()!;
        if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
        throw new InvalidOperationException($"Invalid Cashfree field: {name}.");
    }
    private static string? OptionalScalarText(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(name, out var v))
            return null;
        if (v.ValueKind == JsonValueKind.String)
        {
            var str = v.GetString();
            return string.IsNullOrWhiteSpace(str) ? null : str.Trim();
        }
        if (v.ValueKind == JsonValueKind.Number)
            return v.GetRawText();
        return null;
    }
    private static void Amount(decimal amount)
    {
        if (amount <= 0 || decimal.Round(amount, 2) != amount)
            throw new ArgumentOutOfRangeException(nameof(amount));
    }
    private static void MutationKey(Guid key)
    {
        if (key == Guid.Empty) throw new ArgumentException("Persisted idempotency key is required.");
    }

    public sealed record OrderResult(string GatewayOrderId, string CfOrderId,
        string PaymentSessionId, int CashfreeCredentialId);
    public sealed record PaymentResult(string PaymentId, string OrderId,
        decimal Amount, string Currency, string Status)
    {
        public bool Captured => Status == "SUCCESS";
        public long AmountPaise => checked((long)(Amount * 100m));
    }

    public async Task<OrderResult> CreateOrderWithCredentialAsync(int hospitalId,
        string mode, decimal amount, string orderId, string customerId,
        string customerPhone, Guid idempotencyKey, int? credentialId = null,
        CancellationToken ct = default)
    {
        Amount(amount); MutationKey(idempotencyKey);
        if (string.IsNullOrWhiteSpace(orderId) || orderId.Length < 3 || orderId.Length > 45 ||
            !System.Text.RegularExpressions.Regex.IsMatch(orderId, "^[a-zA-Z0-9_-]+$") ||
            string.IsNullOrWhiteSpace(customerId) || string.IsNullOrWhiteSpace(customerPhone))
            throw new ArgumentException("Valid order and customer details are required.");
        var c = await ResolveAsync(hospitalId, mode, credentialId, true, ct);
        var payload = PaymentModePolicy.BuildCashfreeOrderPayload(
            orderId, amount, customerId, customerPhone, _configuration,
            PaymentModePolicy.CashfreeWebhookFlow.HospitalPayment, mode);
        var result = await SendAsync(c, HttpMethod.Post, "orders", payload, idempotencyKey, ct);
        if (Text(result, "order_id") != orderId || result.GetProperty("order_amount").GetDecimal() != amount ||
            Text(result, "order_currency") != "INR")
            throw new InvalidOperationException("Order response mismatch; reconcile before retrying.");
        return new(orderId, Text(result, "cf_order_id"), Text(result, "payment_session_id"), c.Id);
    }

    public async Task<JsonElement> FetchOrderAsync(int hospitalId, string mode,
        string orderId, int credentialId, CancellationToken ct = default,
        string? expectedCfOrderId = null)
    {
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var response = await SendCoreAsync(c, HttpMethod.Get, $"orders/{Id(orderId)}", null, null, ct);
        var result = response.Root;
        if (Text(result, "order_id") != orderId) throw new InvalidOperationException("Order identity mismatch.");

        var actualCfOrderId = OptionalScalarText(result, "cf_order_id");
        if (!string.IsNullOrWhiteSpace(expectedCfOrderId) &&
            !string.Equals(actualCfOrderId, expectedCfOrderId.Trim(), StringComparison.Ordinal))
        {
            _logger?.LogWarning(
                "Cashfree hospital order cf_order_id mismatch. HospitalId={HospitalId}, CredentialId={CredentialId}, Mode={Mode}, GatewayHost={GatewayHost}, ApiVersion={ApiVersion}, GatewayOrderId={GatewayOrderId}, ExpectedCfOrderId={ExpectedCfOrderId}, ActualCfOrderId={ActualCfOrderId}, RequestReference={RequestReference}, LookupTimestampUtc={LookupTimestampUtc}",
                c.HospitalId, c.Id, c.Mode, response.GatewayHost, response.ApiVersion, orderId, expectedCfOrderId.Trim(), actualCfOrderId ?? "MISSING", response.RequestId, response.TimestampUtc);
            throw new InvalidOperationException("Order cf_order_id mismatch; reconcile before modifying order state.");
        }

        _logger?.LogInformation(
            "Cashfree hospital order lookup succeeded. HospitalId={HospitalId}, CredentialId={CredentialId}, Mode={Mode}, GatewayHost={GatewayHost}, ApiVersion={ApiVersion}, GatewayOrderId={GatewayOrderId}, CfOrderId={CfOrderId}, GatewayOrderStatus={GatewayOrderStatus}, RequestReference={RequestReference}, LookupTimestampUtc={LookupTimestampUtc}",
            c.HospitalId, c.Id, c.Mode, response.GatewayHost, response.ApiVersion, orderId, actualCfOrderId ?? "NONE", NormalizeGatewayStatus(OptionalScalarText(result, "order_status")) ?? "UNKNOWN", response.RequestId, response.TimestampUtc);
        return result;
    }

    public async Task<PaymentResult> FetchPaymentAsync(int hospitalId, string mode,
        string orderId, string paymentId, int credentialId, CancellationToken ct = default)
    {
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var p = await SendAsync(c, HttpMethod.Get, $"orders/{Id(orderId)}/payments/{Id(paymentId)}", null, null, ct);
        if (Text(p, "order_id") != orderId || Text(p, "cf_payment_id") != paymentId)
            throw new InvalidOperationException("Payment identity mismatch.");
        var amount = p.GetProperty("payment_amount").GetDecimal(); Amount(amount);
        return new(paymentId, orderId, amount, Text(p, "payment_currency"), Text(p, "payment_status"));
    }

    public async Task<JsonElement> FetchOrderPaymentsAsync(int hospitalId, string mode,
        string orderId, int credentialId, CancellationToken ct = default)
    {
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var response = await SendCoreAsync(c, HttpMethod.Get, $"orders/{Id(orderId)}/payments", null, null, ct);
        var result = response.Root;
        if (result.ValueKind != JsonValueKind.Array || result.EnumerateArray().Any(p => Text(p, "order_id") != orderId))
            throw new InvalidOperationException("Invalid order payments response.");

        var attemptStatuses = result.EnumerateArray()
            .Select(p => NormalizeGatewayStatus(OptionalScalarText(p, "payment_status")) ?? "UNKNOWN")
            .ToArray();
        _logger?.LogInformation(
            "Cashfree hospital order payments lookup succeeded. HospitalId={HospitalId}, CredentialId={CredentialId}, Mode={Mode}, GatewayHost={GatewayHost}, ApiVersion={ApiVersion}, GatewayOrderId={GatewayOrderId}, AttemptCount={AttemptCount}, PaymentAttemptStatuses={PaymentAttemptStatuses}, RequestReference={RequestReference}, LookupTimestampUtc={LookupTimestampUtc}",
            c.HospitalId, c.Id, c.Mode, response.GatewayHost, response.ApiVersion, orderId, attemptStatuses.Length, attemptStatuses.Length == 0 ? "NONE" : string.Join(",", attemptStatuses), response.RequestId, response.TimestampUtc);
        return result;
    }

    public static string? NormalizeGatewayStatus(string? status) =>
        string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant();

    /// <summary>
    /// Cashfree PG v2023-08-01 definitive unpaid/abandoned payment attempt statuses.
    /// Explicitly excludes INCOMPLETE, PENDING, FLAGGED, SUCCESS, and unknown values
    /// so unsettled or ambiguous attempts never release invoice reservations prematurely.
    /// </summary>
    public static bool IsDefinitivelyUnpaidPaymentStatus(string? paymentStatus)
    {
        var normalized = NormalizeGatewayStatus(paymentStatus);
        return normalized is "FAILED" or "USER_DROPPED" or "CANCELLED" or "VOID" or "NOT_ATTEMPTED";
    }

    public enum OrderRecoveryState
    {
        ActivePayable,
        TerminatedOrExpiredUnpaid,
        TerminationPending,
        Paid,
        HasPendingOrUncertainPayment,
        Uncertain
    }

    public sealed record OrderRecoveryInspection(
        OrderRecoveryState State,
        string GatewayOrderStatus,
        string? SuccessfulPaymentId,
        string? GatewayPaymentStatus,
        bool HasUninitiatedOrDroppedAttempts,
        bool HasTerminalFailedAttempt,
        string? ConflictMessage,
        JsonElement? RawOrder = null,
        JsonElement? RawPayments = null,
        string? ObservedCfOrderId = null);

    /// <summary>
    /// Inspects both Cashfree Get Order and Get Payments for an Order APIs using the order's
    /// pinned hospital credential, currency, and expected amount without modifying remote state.
    /// </summary>
    public async Task<OrderRecoveryInspection> InspectOrderRecoveryAsync(
        int hospitalId,
        string mode,
        string orderId,
        decimal expectedAmount,
        int credentialId,
        CancellationToken ct = default,
        bool allowNotFoundOrder = false,
        string? expectedCfOrderId = null)
    {
        Amount(expectedAmount);
        _ = Id(orderId);
        _ = await ResolveAsync(hospitalId, mode, credentialId, false, ct);

        JsonElement remoteOrder;
        try
        {
            remoteOrder = await FetchOrderAsync(
                hospitalId, mode, orderId, credentialId, ct, expectedCfOrderId);
        }
        catch (CashfreeGatewayException ex) when (allowNotFoundOrder && ex.HttpStatusCode == 404)
        {
            using var syntheticOrder = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                order_id = orderId,
                order_status = "NOT_FOUND"
            }));
            using var emptyPayments = JsonDocument.Parse("[]");
            return new OrderRecoveryInspection(
                OrderRecoveryState.TerminatedOrExpiredUnpaid,
                "NOT_FOUND",
                null,
                null,
                false,
                false,
                null,
                syntheticOrder.RootElement.Clone(),
                emptyPayments.RootElement.Clone(),
                expectedCfOrderId);
        }

        var observedCfOrderId = OptionalScalarText(remoteOrder, "cf_order_id");
        var orderCurrency = Text(remoteOrder, "order_currency");
        if (!string.Equals(orderCurrency, "INR", StringComparison.Ordinal) ||
            !remoteOrder.TryGetProperty("order_amount", out var ordAmtEl) ||
            ordAmtEl.ValueKind != JsonValueKind.Number ||
            !ordAmtEl.TryGetDecimal(out var ordAmt) ||
            ordAmt != expectedAmount)
        {
            throw new InvalidOperationException("Gateway order currency or amount mismatch; reconcile before retrying.");
        }

        var orderStatus = NormalizeGatewayStatus(Text(remoteOrder, "order_status")) ?? "UNKNOWN";
        var payments = await FetchOrderPaymentsAsync(hospitalId, mode, orderId, credentialId, ct);
        var attemptList = payments.EnumerateArray().ToList();
        var attemptStatusSummary = new System.Collections.Generic.List<string>(attemptList.Count);

        var successfulAttempts = new System.Collections.Generic.List<JsonElement>();
        string? latestAttemptStatus = null;
        string? blockingAttemptStatus = null;
        var hasTerminalFailedAttempt = false;
        var hasUninitiatedOrDroppedAttempts = false;

        foreach (var attempt in attemptList)
        {
            var rawPayStatus = attempt.ValueKind == JsonValueKind.Object &&
                               attempt.TryGetProperty("payment_status", out var psEl) &&
                               psEl.ValueKind == JsonValueKind.String
                ? psEl.GetString()
                : null;
            var payStatus = NormalizeGatewayStatus(rawPayStatus) ?? "UNKNOWN";
            attemptStatusSummary.Add(payStatus);
            latestAttemptStatus = payStatus;

            if (payStatus == "SUCCESS")
            {
                successfulAttempts.Add(attempt);
                continue;
            }

            if (payStatus is "FAILED" or "USER_DROPPED" or "CANCELLED" or "VOID")
            {
                hasTerminalFailedAttempt = true;
                hasUninitiatedOrDroppedAttempts = true;
                continue;
            }

            if (payStatus == "NOT_ATTEMPTED")
            {
                hasUninitiatedOrDroppedAttempts = true;
                continue;
            }

            // INCOMPLETE, PENDING, FLAGGED, or unknown attempt statuses must never be assumed unpaid.
            blockingAttemptStatus ??= payStatus;
        }

        OrderRecoveryInspection FinalizeInspection(OrderRecoveryInspection inspection)
        {
            _logger?.LogInformation(
                "Cashfree hospital order recovery inspection completed. HospitalId={HospitalId}, CredentialId={CredentialId}, Mode={Mode}, ApiVersion={ApiVersion}, GatewayOrderId={GatewayOrderId}, CfOrderId={CfOrderId}, GatewayOrderStatus={GatewayOrderStatus}, PaymentAttemptStatuses={PaymentAttemptStatuses}, RecoveryState={RecoveryState}, LookupTimestampUtc={LookupTimestampUtc}",
                hospitalId, credentialId, mode, ApiVersion, orderId, observedCfOrderId ?? "NONE", orderStatus, attemptStatusSummary.Count == 0 ? "NONE" : string.Join(",", attemptStatusSummary), inspection.State, DateTime.UtcNow);
            return inspection;
        }

        if (successfulAttempts.Count > 0)
        {
            if (successfulAttempts.Count != 1)
            {
                return FinalizeInspection(new OrderRecoveryInspection(
                    OrderRecoveryState.HasPendingOrUncertainPayment,
                    orderStatus,
                    null,
                    "SUCCESS",
                    hasUninitiatedOrDroppedAttempts,
                    hasTerminalFailedAttempt,
                    "Multiple successful payment attempts found on Cashfree; manual reconciliation required.",
                    remoteOrder,
                    payments,
                    observedCfOrderId));
            }

            var win = successfulAttempts[0];
            var cfPayId = win.TryGetProperty("cf_payment_id", out var pidEl) ? (pidEl.ValueKind == JsonValueKind.Number ? pidEl.GetRawText() : pidEl.GetString()) : null;
            var payCurrency = win.TryGetProperty("payment_currency", out var curEl) ? curEl.GetString() : null;
            var hasPayAmt = win.TryGetProperty("payment_amount", out var amtEl) &&
                            amtEl.ValueKind == JsonValueKind.Number &&
                            amtEl.TryGetDecimal(out var payAmt) &&
                            payAmt == expectedAmount;

            if (string.IsNullOrWhiteSpace(cfPayId) ||
                !string.Equals(payCurrency, "INR", StringComparison.Ordinal) ||
                !hasPayAmt)
            {
                return FinalizeInspection(new OrderRecoveryInspection(
                    OrderRecoveryState.Uncertain,
                    orderStatus,
                    null,
                    "SUCCESS",
                    hasUninitiatedOrDroppedAttempts,
                    hasTerminalFailedAttempt,
                    "Successful gateway payment details do not match order amount or currency; reconcile manually.",
                    remoteOrder,
                    payments,
                    observedCfOrderId));
            }

            return FinalizeInspection(new OrderRecoveryInspection(
                OrderRecoveryState.Paid,
                orderStatus,
                cfPayId.Trim(),
                "SUCCESS",
                hasUninitiatedOrDroppedAttempts,
                hasTerminalFailedAttempt,
                "Cashfree recorded a completed payment for this order.",
                remoteOrder,
                payments,
                observedCfOrderId));
        }

        var remoteAmountPaid = remoteOrder.TryGetProperty("order_amount_paid", out var paidEl) &&
                               paidEl.ValueKind == JsonValueKind.Number &&
                               paidEl.TryGetDecimal(out var paidDecimal)
            ? paidDecimal
            : 0m;
        if (remoteAmountPaid > 0m)
        {
            return FinalizeInspection(new OrderRecoveryInspection(
                OrderRecoveryState.Paid,
                orderStatus,
                null,
                latestAttemptStatus,
                hasUninitiatedOrDroppedAttempts,
                hasTerminalFailedAttempt,
                "Cashfree reports paid funds on this order; reconcile payment allocation before retrying.",
                remoteOrder,
                payments,
                observedCfOrderId));
        }

        if (!string.IsNullOrWhiteSpace(blockingAttemptStatus))
        {
            var conflictMsg = blockingAttemptStatus switch
            {
                "PENDING" => "A Cashfree payment attempt is currently pending bank confirmation. Check payment status before cancelling or retrying.",
                "INCOMPLETE" => "An incomplete payment attempt exists on Cashfree and has not reached a terminal unpaid status. Reconcile before cancelling or retrying.",
                "FLAGGED" => "A flagged payment attempt requires Cashfree verification before cancelling or retrying.",
                _ => $"An unresolved payment attempt (status: {blockingAttemptStatus}) exists on Cashfree. Reconcile before cancelling or retrying."
            };
            return FinalizeInspection(new OrderRecoveryInspection(
                OrderRecoveryState.HasPendingOrUncertainPayment,
                orderStatus,
                null,
                blockingAttemptStatus,
                hasUninitiatedOrDroppedAttempts,
                hasTerminalFailedAttempt,
                conflictMsg,
                remoteOrder,
                payments,
                observedCfOrderId));
        }

        return FinalizeInspection(orderStatus switch
        {
            "PAID" => new OrderRecoveryInspection(
                OrderRecoveryState.Paid,
                orderStatus,
                null,
                latestAttemptStatus,
                hasUninitiatedOrDroppedAttempts,
                hasTerminalFailedAttempt,
                "Cashfree order status is PAID; reconcile and allocate payment before retrying.",
                remoteOrder,
                payments,
                observedCfOrderId),
            "TERMINATION_REQUESTED" => new OrderRecoveryInspection(
                OrderRecoveryState.TerminationPending,
                orderStatus,
                null,
                latestAttemptStatus,
                hasUninitiatedOrDroppedAttempts,
                hasTerminalFailedAttempt,
                "Cashfree is processing cancellation for this order. Waiting for Cashfree cancellation confirmation.",
                remoteOrder,
                payments,
                observedCfOrderId),
            "TERMINATED" or "EXPIRED" or "CANCELLED" => new OrderRecoveryInspection(
                OrderRecoveryState.TerminatedOrExpiredUnpaid,
                orderStatus,
                null,
                latestAttemptStatus,
                hasUninitiatedOrDroppedAttempts,
                hasTerminalFailedAttempt,
                null,
                remoteOrder,
                payments,
                observedCfOrderId),
            "ACTIVE" => new OrderRecoveryInspection(
                OrderRecoveryState.ActivePayable,
                orderStatus,
                null,
                latestAttemptStatus,
                hasUninitiatedOrDroppedAttempts,
                hasTerminalFailedAttempt,
                null,
                remoteOrder,
                payments,
                observedCfOrderId),
            _ => new OrderRecoveryInspection(
                OrderRecoveryState.Uncertain,
                orderStatus,
                null,
                latestAttemptStatus,
                hasUninitiatedOrDroppedAttempts,
                hasTerminalFailedAttempt,
                $"Unrecognized Cashfree order status ({orderStatus}); reconcile before modifying reservations.",
                remoteOrder,
                payments,
                observedCfOrderId)
        });
    }

    /// <summary>
    /// Safely inspects and terminates an unpaid Cashfree order using deterministic idempotency:
    /// - ACTIVE (with zero live/incomplete/successful attempts): sends PATCH TERMINATED once and polls boundedly.
    /// - TERMINATION_REQUESTED: never re-submits PATCH; polls boundedly and returns TerminationPending if still processing.
    /// - TERMINATED / EXPIRED: confirms zero live/incomplete/successful attempts before allowing local release.
    /// - PAID: returns Paid so callers verify and allocate rather than cancelling.
    /// </summary>
    public async Task<OrderRecoveryInspection> InspectAndTerminateOrderAsync(
        int hospitalId,
        string mode,
        string orderId,
        decimal expectedAmount,
        int credentialId,
        Guid idempotencyKey,
        CancellationToken ct = default,
        bool allowNotFoundOrder = false,
        string? expectedCfOrderId = null)
    {
        MutationKey(idempotencyKey);
        _ = Id(orderId);
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);

        var inspection = await InspectOrderRecoveryAsync(
            hospitalId, mode, orderId, expectedAmount, credentialId, ct, allowNotFoundOrder, expectedCfOrderId);

        if (inspection.State == OrderRecoveryState.TerminationPending)
        {
            for (var attempt = 0; inspection.State == OrderRecoveryState.TerminationPending && attempt < 2; attempt++)
            {
                await Task.Delay(150, ct);
                inspection = await InspectOrderRecoveryAsync(
                    hospitalId, mode, orderId, expectedAmount, credentialId, ct, allowNotFoundOrder: false, expectedCfOrderId);
            }
            return inspection;
        }

        if (inspection.State != OrderRecoveryState.ActivePayable)
            return inspection;

        var response = await SendAsync(c, HttpMethod.Patch, $"orders/{Id(orderId)}",
            new { order_status = "TERMINATED" }, idempotencyKey, ct);
        if (Text(response, "order_id") != orderId)
            throw new InvalidOperationException("Order termination response identity mismatch.");
        var patchCfOrderId = OptionalScalarText(response, "cf_order_id");
        if (!string.IsNullOrWhiteSpace(expectedCfOrderId) &&
            !string.Equals(patchCfOrderId, expectedCfOrderId.Trim(), StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Order termination cf_order_id mismatch; reconcile before releasing reservation.");
        }

        var after = await InspectOrderRecoveryAsync(
            hospitalId, mode, orderId, expectedAmount, credentialId, ct, allowNotFoundOrder: false, expectedCfOrderId);
        for (var attempt = 0; after.State == OrderRecoveryState.TerminationPending && attempt < 3; attempt++)
        {
            await Task.Delay(200, ct);
            after = await InspectOrderRecoveryAsync(
                hospitalId, mode, orderId, expectedAmount, credentialId, ct, allowNotFoundOrder: false, expectedCfOrderId);
        }

        return after;
    }

    /// <summary>
    /// Terminates an unpaid Cashfree order and confirms no live, incomplete, or successful
    /// payment exists before local invoice reservations are released.
    /// </summary>
    public async Task<JsonElement> TerminateOrderAsync(int hospitalId, string mode,
        string orderId, int credentialId, Guid idempotencyKey,
        CancellationToken ct = default, bool allowNotFoundOrder = false)
    {
        MutationKey(idempotencyKey);
        _ = Id(orderId);

        var before = await FetchOrderAsync(hospitalId, mode, orderId, credentialId, ct)
            .ContinueWith(t => t, TaskScheduler.Default);

        // Preserve behavior when order lookup is optional (e.g. Creating/Failed) or derive expected amount from Cashfree order.
        JsonElement initialOrder;
        try
        {
            initialOrder = await before;
        }
        catch (CashfreeGatewayException ex) when (allowNotFoundOrder && ex.HttpStatusCode == 404)
        {
            using var synthetic = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                order_id = orderId,
                order_status = "TERMINATED"
            }));
            return synthetic.RootElement.Clone();
        }

        var expectedAmount = initialOrder.GetProperty("order_amount").GetDecimal();
        var outcome = await InspectAndTerminateOrderAsync(
            hospitalId, mode, orderId, expectedAmount, credentialId, idempotencyKey, ct, allowNotFoundOrder);

        if (outcome.State == OrderRecoveryState.TerminatedOrExpiredUnpaid && outcome.RawOrder.HasValue)
            return outcome.RawOrder.Value;

        throw new InvalidOperationException(outcome.ConflictMessage ?? "Order termination outcome requires reconciliation.");
    }

    public async Task<bool> VerifyCapturedOrderPaymentAsync(int hospitalId, string mode,
        string gatewayOrderId, string gatewayPaymentId, decimal expectedAmount,
        int credentialId, CancellationToken ct = default)
    {
        Amount(expectedAmount);
        var order = await FetchOrderAsync(hospitalId, mode, gatewayOrderId, credentialId, ct);
        var p = await FetchPaymentAsync(hospitalId, mode, gatewayOrderId, gatewayPaymentId, credentialId, ct);
        return Text(order, "order_status") == "PAID" && Text(order, "order_currency") == "INR" &&
            order.GetProperty("order_amount").GetDecimal() == expectedAmount &&
            p.Captured && p.Currency == "INR" && p.Amount == expectedAmount;
    }

    // Fixed amount link transport. Calls Cashfree Hosted Payment Links APIs and verifies
    // linked orders and payments before link allocation or reservation release.
    public async Task<JsonElement> CreatePaymentLinkAsync(int hospitalId, string mode,
        string linkId, decimal amount, string customerPhone, string purpose,
        DateTimeOffset expiresAt, int credentialId, Guid idempotencyKey,
        CancellationToken ct = default)
    {
        Amount(amount); MutationKey(idempotencyKey); _ = Id(linkId);
        if (linkId.Length > 50 || string.IsNullOrWhiteSpace(customerPhone) ||
            string.IsNullOrWhiteSpace(purpose) || expiresAt <= DateTimeOffset.UtcNow)
            throw new ArgumentException("Invalid payment link details.");
        var c = await ResolveAsync(hospitalId, mode, credentialId, true, ct);
        var result = await SendAsync(c, HttpMethod.Post, "links", new
        {
            link_id = linkId,
            link_amount = amount,
            link_currency = "INR",
            link_purpose = purpose,
            link_partial_payments = false,
            link_auto_reminders = false,
            link_expiry_time = expiresAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            customer_details = new { customer_phone = customerPhone },
            link_notify = new { send_sms = false, send_email = false }
        }, idempotencyKey, ct);
        if (Text(result, "link_id") != linkId || Text(result, "link_currency") != "INR" ||
            result.GetProperty("link_amount").GetDecimal() != amount ||
            !Uri.TryCreate(Text(result, "link_url"), UriKind.Absolute, out var url) || url.Scheme != "https")
            throw new InvalidOperationException("Payment link response mismatch; reconcile before retrying.");
        return result;
    }

    public async Task<JsonElement> FetchPaymentLinkAsync(int hospitalId, string mode,
        string linkId, int credentialId, CancellationToken ct = default)
    {
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var result = await SendAsync(c, HttpMethod.Get, $"links/{Id(linkId)}", null, null, ct);
        if (Text(result, "link_id") != linkId)
            throw new InvalidOperationException("Payment link identity mismatch.");
        return result;
    }

    public async Task<JsonElement> FetchPaymentLinkOrdersAsync(int hospitalId, string mode,
        string linkId, int credentialId, CancellationToken ct = default)
    {
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var result = await SendAsync(c, HttpMethod.Get, $"links/{Id(linkId)}/orders", null, null, ct);
        if (result.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Invalid linked order list.");
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var order in result.EnumerateArray())
        {
            var orderId = Text(order, "order_id");
            _ = Id(orderId);
            if (!seen.Add(orderId) || Text(order, "order_currency") != "INR")
                throw new InvalidOperationException("Duplicate or unsupported linked order.");
        }
        return result;
    }

    // Cancellation is a remote mutation. Persist its distinct idempotency key
    // before calling. Never release local reservations based on this response alone.
    public async Task<JsonElement> CancelPaymentLinkAsync(int hospitalId, string mode,
        string linkId, int credentialId, Guid idempotencyKey, CancellationToken ct = default)
    {
        MutationKey(idempotencyKey);
        _ = Id(linkId);
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var before = await FetchPaymentLinkAsync(hospitalId, mode, linkId, credentialId, ct);
        var status = Text(before, "link_status");
        if (status == "CANCELLED")
            return before;
        if (status != "ACTIVE" || before.GetProperty("link_amount_paid").GetDecimal() != 0m)
            throw new InvalidOperationException("Link is not eligible for cancellation; reconcile first.");

        var response = await SendAsync(c, HttpMethod.Post, $"links/{Id(linkId)}/cancel",
            null, idempotencyKey, ct);
        if (Text(response, "link_id") != linkId)
            throw new InvalidOperationException("Cancellation response identity mismatch.");

        var confirmed = await FetchPaymentLinkAsync(hospitalId, mode, linkId, credentialId, ct);
        if (Text(confirmed, "link_status") != "CANCELLED" ||
            confirmed.GetProperty("link_amount_paid").GetDecimal() != 0m)
            throw new InvalidOperationException("Cancellation outcome requires reconciliation.");
        return confirmed;
    }

    public sealed record VerifiedLinkPayment(string GatewayOrderId, string CfOrderId,
        string GatewayPaymentId, decimal Amount, string Currency);

    // Read-only verification for fixed-amount links. The caller must independently
    // validate the persisted link identity and allocate under SQL transaction locks.
    // Null means a unique successful payment was not established, not that a
    // reservation may be released.
    public async Task<VerifiedLinkPayment?> VerifyPaymentLinkPaymentAsync(
        int hospitalId, string mode, string linkId, decimal expectedAmount,
        int credentialId, CancellationToken ct = default)
    {
        Amount(expectedAmount);
        var link = await FetchPaymentLinkAsync(hospitalId, mode, linkId, credentialId, ct);
        if (Text(link, "link_currency") != "INR" ||
            link.GetProperty("link_amount").GetDecimal() != expectedAmount ||
            link.GetProperty("link_partial_payments").ValueKind != JsonValueKind.False)
            throw new InvalidOperationException("Fixed payment link identity or amount mismatch.");

        if (Text(link, "link_status") != "PAID" ||
            link.GetProperty("link_amount_paid").GetDecimal() != expectedAmount)
            return null;

        var orders = await FetchPaymentLinkOrdersAsync(hospitalId, mode, linkId, credentialId, ct);
        VerifiedLinkPayment? match = null;
        foreach (var row in orders.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var orderId = Text(row, "order_id");
            var attempts = await FetchOrderPaymentsAsync(hospitalId, mode, orderId, credentialId, ct);
            foreach (var payment in attempts.EnumerateArray())
            {
                if (Text(payment, "payment_status") != "SUCCESS")
                    continue;
                var paymentId = Text(payment, "cf_payment_id");
                _ = Id(paymentId);
                if (match != null ||
                    !await VerifyCapturedOrderPaymentAsync(hospitalId, mode, orderId,
                        paymentId, expectedAmount, credentialId, ct))
                    throw new InvalidOperationException("Ambiguous or mismatched successful linked payment.");
                var order = await FetchOrderAsync(hospitalId, mode, orderId, credentialId, ct);
                if (Text(order, "cf_order_id") != Text(row, "cf_order_id"))
                    throw new InvalidOperationException("Linked order identity changed.");
                match = new VerifiedLinkPayment(orderId, Text(order, "cf_order_id"),
                    paymentId, expectedAmount, "INR");
            }
        }
        return match;
    }

    /// <summary>
    /// Verifies that every gateway order created for a Cashfree payment link is unpaid
    /// and has no successful or in-flight payment attempts before releasing reservations.
    /// </summary>
    public async Task<bool> AreAllPaymentLinkOrdersUnpaidAsync(
        int hospitalId, string mode, string linkId, int credentialId,
        CancellationToken ct = default)
    {
        var orders = await FetchPaymentLinkOrdersAsync(hospitalId, mode, linkId, credentialId, ct);
        foreach (var row in orders.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var orderId = Text(row, "order_id");
            var remoteOrder = await FetchOrderAsync(hospitalId, mode, orderId, credentialId, ct);
            if (string.Equals(Text(remoteOrder, "order_status"), "PAID", StringComparison.OrdinalIgnoreCase))
                return false;
            if (remoteOrder.TryGetProperty("order_amount_paid", out var paidEl) &&
                paidEl.ValueKind == JsonValueKind.Number &&
                paidEl.TryGetDecimal(out var paidAmount) &&
                paidAmount > 0m)
                return false;

            var attempts = await FetchOrderPaymentsAsync(hospitalId, mode, orderId, credentialId, ct);
            if (attempts.EnumerateArray().Any(p => Text(p, "payment_status") is not
                    ("FAILED" or "USER_DROPPED" or "CANCELLED" or "VOID")))
                return false;
        }
        return true;
    }

    // rawBody must be the unmodified request bytes; callers must deduplicate events.
    public async Task<bool> VerifyWebhookSignatureAsync(int hospitalId, string mode,
        byte[] rawBody, string timestamp, string signature, int credentialId,
        CancellationToken ct = default)
    {
        if (rawBody == null || rawBody.Length == 0 || rawBody.Length > CashfreeWebhookRequestReader.MaxWebhookBodyBytes ||
            !CashfreeWebhookRequestReader.TryValidateWebhookTimestamp(timestamp) ||
            !CashfreeWebhookRequestReader.TryDecodeCanonicalSignature(signature, out _))
            return false;

        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var secret = _store.DecryptSecretKey(c.EncryptedSecretKey);
        return CashfreeWebhookRequestReader.VerifyHmacSignature(rawBody, timestamp, signature, secret);
    }

    // Authenticates webhooks belonging to another shared-merchant payment flow or
    // Cashfree Dashboard endpoint tests against verified hospital credentials in mode.
    public async Task<bool> VerifyWebhookSignatureForModeAsync(string mode,
        byte[] rawBody, string timestamp, string signature,
        CancellationToken ct = default)
    {
        if (!PaymentModePolicy.IsValidMode(mode) ||
            rawBody == null || rawBody.Length == 0 ||
            rawBody.Length > CashfreeWebhookRequestReader.MaxWebhookBodyBytes ||
            !CashfreeWebhookRequestReader.TryValidateWebhookTimestamp(timestamp) ||
            !CashfreeWebhookRequestReader.TryDecodeCanonicalSignature(signature, out _))
            return false;

        var now = DateTime.UtcNow;
        var gracePeriodStart = now.AddDays(-7);
        var credentials = await _db.CashfreeMerchantCredentials
            .AsNoTracking()
            .Where(x => x.Provider == CashfreeMerchantCredential.ProviderCashfree &&
                x.MerchantType == CashfreeMerchantCredential.MerchantTypeHospital &&
                x.HospitalId != null && x.Mode == mode && x.IsVerified &&
                ((x.IsActive && x.RetiredAt == null) ||
                 (!x.IsActive && x.RetiredAt.HasValue &&
                  x.RetiredAt.Value >= gracePeriodStart && x.RetiredAt.Value <= now)))
            .OrderByDescending(x => x.IsActive)
            .ThenByDescending(x => x.CreatedAt)
            .ToListAsync(ct);

        foreach (var credential in credentials)
        {
            if (credential.HospitalId is not > 0 ||
                !credential.MatchesHistoricalPayment(
                    CashfreeMerchantCredential.MerchantTypeHospital,
                    credential.HospitalId.Value,
                    mode))
                continue;

            string secret;
            try
            {
                secret = _store.DecryptSecretKey(credential.EncryptedSecretKey);
            }
            catch (Exception)
            {
                continue;
            }

            if (CashfreeWebhookRequestReader.VerifyHmacSignature(rawBody, timestamp, signature, secret))
                return true;
        }

        return false;
    }

    // Callers must reserve refundable balance transactionally before calling.
    public async Task<JsonElement> RefundAsync(int hospitalId, string mode, string orderId,
        string paymentId, string refundId, decimal amount, string? reason,
        int credentialId, Guid idempotencyKey, CancellationToken ct = default)
    {
        Amount(amount); MutationKey(idempotencyKey); _ = Id(refundId);
        var p = await FetchPaymentAsync(hospitalId, mode, orderId, paymentId, credentialId, ct);
        if (!p.Captured || p.Currency != "INR" || amount > p.Amount)
            throw new InvalidOperationException("Payment is not eligible for refund.");
        var payments = await FetchOrderPaymentsAsync(hospitalId, mode, orderId, credentialId, ct);
        var successful = payments.EnumerateArray().Where(x => Text(x, "payment_status") == "SUCCESS").ToArray();
        if (successful.Length != 1 || Text(successful[0], "cf_payment_id") != paymentId)
            throw new InvalidOperationException("Ambiguous successful payment; manual review required.");
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var r = await SendAsync(c, HttpMethod.Post, $"orders/{Id(orderId)}/refunds", new
        {
            refund_id = refundId,
            refund_amount = amount,
            refund_note = reason ?? "Hospital initiated refund"
        }, idempotencyKey, ct);
        if (Text(r, "order_id") != orderId || Text(r, "refund_id") != refundId ||
            Text(r, "cf_payment_id") != paymentId || r.GetProperty("refund_amount").GetDecimal() != amount)
            throw new InvalidOperationException("Refund response mismatch; manual reconciliation required.");
        return r;
    }

    public async Task<JsonElement> FetchRefundAsync(int hospitalId, string mode,
        string orderId, string refundId, int credentialId, CancellationToken ct = default)
    {
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var r = await SendAsync(c, HttpMethod.Get, $"orders/{Id(orderId)}/refunds/{Id(refundId)}", null, null, ct);
        if (Text(r, "order_id") != orderId || Text(r, "refund_id") != refundId)
            throw new InvalidOperationException("Refund identity mismatch.");
        return r;
    }

    public async Task<JsonElement> FetchOrderRefundsAsync(int hospitalId, string mode,
        string orderId, int credentialId, CancellationToken ct = default)
    {
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var r = await SendAsync(c, HttpMethod.Get, $"orders/{Id(orderId)}/refunds", null, null, ct);
        if (r.ValueKind != JsonValueKind.Array || r.EnumerateArray().Any(x => Text(x, "order_id") != orderId))
            throw new InvalidOperationException("Invalid refund list.");
        return r;
    }

    // Dispute retrieval uses the existing separate API version. The caller must
    // verify amount, currency and original payment ledger before writing local state.
    public async Task<JsonElement> FetchOrderDisputesAsync(int hospitalId,
        string mode, string orderId, int credentialId, CancellationToken ct = default)
    {
        var path = $"orders/{Id(orderId)}/disputes";
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var result = await SendAsync(c, HttpMethod.Get, path, null, null, ct,
            apiVersion: DisputeApiVersion);
        return ValidateDisputeList(result, "order_id", orderId);
    }

    public async Task<JsonElement> FetchPaymentDisputesAsync(int hospitalId,
        string mode, string paymentId, int credentialId, CancellationToken ct = default)
    {
        var path = $"payments/{Id(paymentId)}/disputes";
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var result = await SendAsync(c, HttpMethod.Get, path, null, null, ct,
            apiVersion: DisputeApiVersion);
        return ValidateDisputeList(result, "cf_payment_id", paymentId);
    }

    public async Task<JsonElement> FetchDisputeAsync(int hospitalId,
        string mode, string disputeId, int credentialId, CancellationToken ct = default)
    {
        var path = $"disputes/{Id(disputeId)}";
        var c = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var result = await SendAsync(c, HttpMethod.Get, path, null, null, ct,
            apiVersion: DisputeApiVersion);
        if (result.ValueKind != JsonValueKind.Object || Text(result, "dispute_id") != disputeId)
            throw new InvalidOperationException("Dispute response identity or schema mismatch.");
        return result;
    }

    private static JsonElement ValidateDisputeList(JsonElement result, string scopeField, string expectedId)
    {
        // Do not silently interpret an unknown envelope as an empty list.
        if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() > 100)
            throw new InvalidOperationException("Unsupported or oversized Cashfree dispute list.");
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var row in result.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Invalid dispute list item.");
            var disputeId = Text(row, "dispute_id");
            _ = Id(disputeId);
            if (!seen.Add(disputeId))
                throw new InvalidOperationException("Duplicate dispute identity.");
            // Summary rows may omit the scope; the service must fetch and verify
            // every detail independently before persisting any dispute.
            if (row.TryGetProperty(scopeField, out _) && Text(row, scopeField) != expectedId)
                throw new InvalidOperationException("Dispute list scope mismatch.");
        }
        return result;
    }

    // Read-only preflight for a future durable dispute action reservation.
    // This does not authorize accepting a dispute or transmitting evidence.
    public async Task<JsonElement> VerifyDisputeActionContextAsync(int hospitalId, string mode,
        string disputeId, string orderId, string paymentId, decimal disputeAmount,
        decimal originalPaymentAmount, int credentialId, CancellationToken ct = default)
    {
        Amount(disputeAmount);
        Amount(originalPaymentAmount);
        _ = Id(disputeId); _ = Id(orderId); _ = Id(paymentId);
        if (disputeAmount > originalPaymentAmount)
            throw new InvalidOperationException("Dispute exceeds original payment amount.");
        if (!await VerifyCapturedOrderPaymentAsync(hospitalId, mode, orderId, paymentId,
                originalPaymentAmount, credentialId, ct))
            throw new InvalidOperationException("Original captured payment could not be verified.");
        var dispute = await FetchDisputeAsync(hospitalId, mode, disputeId, credentialId, ct);
        if (Text(dispute, "order_id") != orderId || Text(dispute, "cf_payment_id") != paymentId ||
            Text(dispute, "dispute_currency") != "INR" ||
            !dispute.TryGetProperty("dispute_amount", out var amount) ||
            amount.ValueKind != JsonValueKind.Number || !amount.TryGetDecimal(out var actual) ||
            actual != disputeAmount)
            throw new InvalidOperationException("Dispute payment mapping or amount mismatch.");
        var status = Text(dispute, "dispute_status");
        if (status.Length > 100 || status != status.Trim())
            throw new InvalidOperationException("Invalid dispute status.");
        return dispute;
    }

    // Dispute writes remain disabled until the provider contract and the
    // execution/recovery workflow are verified. Check durable reservations
    // independently of caller-supplied identifiers; never send patient data here.
    private async Task RequireDisputeReservationAsync(int hospitalId, string mode,
        string disputeId, int credentialId, Guid key, string action, CancellationToken ct)
    {
        MutationKey(key);
        _ = Id(disputeId);
        _ = await ResolveAsync(hospitalId, mode, credentialId, false, ct);
        var rows = await _db.Set<HospitalPaymentDisputeAction>().AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.Mode == mode &&
                x.Provider == "Cashfree" && x.CashfreeCredentialId == credentialId &&
                x.GatewayDisputeId == disputeId && x.GatewayIdempotencyKey == key)
            .Take(2).ToListAsync(ct);
        if (rows.Count != 1)
            throw new InvalidOperationException("Unique durable dispute action reservation required.");
        var row = rows[0];
        if (row.ActionType != action || row.Status != HospitalPaymentDispute.ActionStatusProcessing ||
            row.RequiresManualReview || row.GatewayActionPerformed || row.GatewayActionVerified)
            throw new InvalidOperationException("Dispute action is not reserved for execution.");
        var dispute = await _db.HospitalPaymentDisputes.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == row.HospitalPaymentDisputeId &&
                x.HospitalId == hospitalId, ct);
        if (dispute == null || dispute.Provider != "Cashfree" || dispute.Mode != mode ||
            dispute.CashfreeCredentialId != credentialId || dispute.GatewayDisputeId != disputeId ||
            dispute.BranchId != row.BranchId || dispute.IsClosed || dispute.RequiresManualReview ||
            dispute.IsEvidenceDeadlineExpired || dispute.LastGatewayActionIdempotencyKey != key ||
            dispute.LastRequestedAction != action ||
            dispute.LastActionStatus != HospitalPaymentDispute.ActionStatusProcessing)
            throw new InvalidOperationException("Dispute reservation identity or eligibility mismatch.");
        // A read-only reservation check is not an execution lock.
        // A future executor must atomically claim the action before sending a request.
    }

    public async Task<JsonElement> AcceptDisputeAsync(int hospitalId, string mode,
        string disputeId, int credentialId, Guid idempotencyKey,
        CancellationToken ct = default)
    {
        await RequireDisputeReservationAsync(hospitalId, mode, disputeId, credentialId,
            idempotencyKey, HospitalPaymentDispute.ActionAccept, ct);
        throw new NotSupportedException(
            "Cashfree dispute acceptance is disabled pending verified gateway contract and execution workflow.");
    }

    public async Task<JsonElement> SubmitDisputeEvidenceAsync(int hospitalId, string mode,
        string disputeId, int credentialId, Guid idempotencyKey,
        JsonElement evidence, CancellationToken ct = default)
    {
        MutationKey(idempotencyKey);
        _ = Id(disputeId);
        if (evidence.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Evidence must be a structured object.", nameof(evidence));
        await RequireDisputeReservationAsync(hospitalId, mode, disputeId, credentialId,
            idempotencyKey, HospitalPaymentDispute.ActionSubmitEvidence, ct);
        throw new NotSupportedException(
            "Cashfree evidence submission is disabled pending verified gateway contract and approved evidence handling.");
    }
}
