using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.DTOs;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace AuthDemo.Tests;

public sealed class HospitalCancellationReconciliationTests
{
    private const string HospSecret = "cfsk_hosp_cancel_rec_secret_123456";

    private sealed class CapturingInfoLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            Entries.Enqueue($"[{logLevel}] {formatter(state, exception)}");
        }
    }

    private static CashfreeMerchantCredential SeedHospitalMerchant(
        AppDbContext db,
        TestCmsFixture fixture,
        int hospitalId,
        string appId = "CF_APP_HOSP_CAN_1",
        string secret = HospSecret,
        string mode = "Live")
    {
        db.HospitalMerchantSettings.Add(new HospitalMerchantSetting
        {
            HospitalId = hospitalId,
            Provider = HospitalMerchantSetting.ProviderCashfree,
            MerchantName = $"Hospital {hospitalId}",
            Mode = mode,
            IsEnabled = true,
            IsCredentialVerified = true,
            KycStatus = HospitalMerchantSetting.KycApproved
        });

        var cred = new CashfreeMerchantCredential
        {
            Provider = CashfreeMerchantCredential.ProviderCashfree,
            MerchantType = CashfreeMerchantCredential.MerchantTypeHospital,
            HospitalId = hospitalId,
            Mode = mode,
            EncryptedAppId = fixture.CredentialStore.Encrypt(appId),
            EncryptedSecretKey = fixture.CredentialStore.Encrypt(secret),
            Version = 1,
            IsActive = true,
            IsVerified = true,
            CreatedAt = DateTime.UtcNow
        };
        db.CashfreeMerchantCredentials.Add(cred);
        db.SaveChanges();
        return cred;
    }

    private static HospitalPaymentOrder SeedOrder(
        AppDbContext db,
        Hospital hosp,
        Branch branch,
        Patient patient,
        Billing bill,
        CashfreeMerchantCredential cred,
        decimal amount,
        string status = "TerminationRequested",
        string? localOrderId = null,
        string? gatewayOrderId = null,
        string? cfOrderId = null,
        DateTime? createdAt = null)
    {
        var localId = localOrderId ?? Guid.NewGuid().ToString("N");
        var gwId = gatewayOrderId ?? $"hosp_{localId}";
        var order = new HospitalPaymentOrder
        {
            LocalOrderId = localId,
            GatewayOrderId = gwId,
            CfOrderId = cfOrderId ?? $"cf_{gwId}",
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            BillingId = bill.Id,
            PatientId = patient.Id,
            CashfreeCredentialId = cred.Id,
            Amount = amount,
            Currency = "INR",
            Mode = cred.Mode,
            Status = status,
            PaymentSessionId = $"session_{gwId}",
            IdempotencyKey = $"qr:{localId}",
            CreatedAt = createdAt ?? DateTime.UtcNow.AddMinutes(-10),
            ExpiresAt = DateTime.UtcNow.AddMinutes(20)
        };
        db.HospitalPaymentOrders.Add(order);
        db.SaveChanges();
        return order;
    }

    private static Dictionary<string, string?> WorkerConfig(
        bool cancellationRecoveryEnabled = true,
        bool autoAllocationEnabled = false,
        int cancellationMinAgeMinutes = 0,
        int minAgeMinutes = 15,
        int batchSize = 10) => new(StringComparer.OrdinalIgnoreCase)
        {
            ["HospitalReconciliationWorker:Enabled"] = "true",
            ["HospitalReconciliationWorker:CancellationRecoveryEnabled"] = cancellationRecoveryEnabled ? "true" : "false",
            ["HospitalReconciliationWorker:CancellationMinimumAgeMinutes"] = cancellationMinAgeMinutes.ToString(),
            ["HospitalReconciliationWorker:MinimumAgeMinutes"] = minAgeMinutes.ToString(),
            ["HospitalReconciliationWorker:BatchSize"] = batchSize.ToString(),
            ["HospitalPaymentRecovery:AutomaticAllocationEnabled"] = autoAllocationEnabled ? "true" : "false"
        };

    private static HttpResponseMessage OrderJsonResponse(
        string orderId,
        decimal amount,
        string orderStatus,
        string? cfOrderId = null,
        decimal amountPaid = 0m,
        string requestId = "cf_req_order_1")
    {
        return StubHttpMessageHandler.Json(
            new
            {
                cf_order_id = cfOrderId ?? $"cf_{orderId}",
                order_id = orderId,
                order_amount = amount,
                order_amount_paid = amountPaid,
                order_currency = "INR",
                order_status = orderStatus,
                order_expiry_time = DateTimeOffset.UtcNow.AddMinutes(25).ToString("o"),
                payment_session_id = $"session_secret_token_{orderId}",
                customer_details = new
                {
                    customer_id = "cust_secret_1",
                    customer_phone = "9998887776",
                    customer_email = "patient@example.com"
                }
            },
            HttpStatusCode.OK,
            new Dictionary<string, string> { ["x-request-id"] = requestId });
    }

    [Fact]
    public async Task Bill48ValidationCase_TerminationRequestedWithRemoteTerminatedUnpaid_RecoversCleanlyAndReleasesBalance()
    {
        const decimal amount = 195.09m;
        const string bill48LocalOrderId = "266c6683444b4db58cb1c14d90849082";
        var patchCount = 0;

        using var fixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: true),
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Patch && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    Interlocked.Increment(ref patchCount);
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, amount, "TERMINATED");
                }
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^2];
                    return StubHttpMessageHandler.Json(new[]
                    {
                        new
                        {
                            cf_payment_id = "cf_pay_dropped_48",
                            order_id = ordId,
                            payment_amount = amount,
                            payment_currency = "INR",
                            payment_status = "NOT_ATTEMPTED"
                        }
                    });
                }
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, amount, "TERMINATED");
                }
                if (req.Method == HttpMethod.Post && path.EndsWith("/orders", StringComparison.OrdinalIgnoreCase))
                {
                    var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    var ordId = JsonDocument.Parse(body).RootElement.GetProperty("order_id").GetString()!;
                    return OrderJsonResponse(ordId, amount, "ACTIVE");
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill48) = fixture.SeedHospitalInvoice(
            db, suffix: "BILL48", amount: amount, billingType: "Pharmacy");
        var cred = SeedHospitalMerchant(db, fixture, hosp.Id);
        var order = SeedOrder(db, hosp, branch, patient, bill48, cred, amount,
            status: "TerminationRequested", localOrderId: bill48LocalOrderId,
            gatewayOrderId: $"hosp_{bill48LocalOrderId}");

        var pharmacist = TestCmsFixture.MakeUser(501, "Pharmacist", hosp.Id, branch.Id);
        var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, pharmacist);
        var qrCtrl = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, pharmacist);
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<HospitalPaymentQrsController>>();
        var gw = scope.ServiceProvider.GetRequiredService<HospitalCashfreeGatewayService>();
        var alloc = scope.ServiceProvider.GetRequiredService<HospitalPaymentAllocationService>();

        // 1. Check billing orders before recovery: full ₹195.09 reserved cleanly.
        var beforeOrders = await payCtrl.GetBillingOrders(bill48.Id, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(beforeOrders));
        Assert.Equal(0m, TestCmsFixture.JsonBodyOf(beforeOrders).GetProperty("availableAmount").GetDecimal());
        Assert.Equal(amount, TestCmsFixture.JsonBodyOf(beforeOrders).GetProperty("reservedAmount").GetDecimal());

        // 2. Reconcile via QR reconcile endpoint returns authoritative Cancelled + released balance.
        var recRes = await qrCtrl.ReconcileQrOrder(bill48LocalOrderId, gw, alloc, logger, waitForPayment: false, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(recRes));
        var recJson = TestCmsFixture.JsonBodyOf(recRes);
        Assert.Equal("Cancelled", recJson.GetProperty("status").GetString());
        Assert.Equal("TERMINATED", recJson.GetProperty("gatewayOrderStatus").GetString());
        Assert.Equal("NOT_ATTEMPTED", recJson.GetProperty("gatewayPaymentStatus").GetString());
        Assert.True(recJson.GetProperty("reservationReleased").GetBoolean());
        Assert.True(recJson.GetProperty("reservationReleaseConfirmed").GetBoolean());
        Assert.False(recJson.GetProperty("terminationRequested").GetBoolean());
        Assert.False(recJson.GetProperty("requiresReconciliation").GetBoolean());
        Assert.True(recJson.GetProperty("canRetryPayment").GetBoolean());
        Assert.False(recJson.GetProperty("paymentConfirmed").GetBoolean());
        Assert.Equal(amount, recJson.GetProperty("availableAmount").GetDecimal());
        Assert.Equal(0, patchCount); // Never issues PATCH during termination reconciliation

        // 3. After release, fresh UPI QR succeeds with new key and order.
        var freshQr = await qrCtrl.Create(new HospitalPaymentQrsController.CreateQrRequest
        {
            BillingId = bill48.Id,
            Amount = amount,
            IdempotencyKey = "bill48_fresh_after_term"
        }, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(freshQr));
        var freshQrJson = TestCmsFixture.JsonBodyOf(freshQr);
        var freshLocalId = freshQrJson.TryGetProperty("localOrderId", out var lo1)
            ? lo1.GetString()
            : freshQrJson.GetProperty("LocalOrderId").GetString();
        Assert.NotEqual(bill48LocalOrderId, freshLocalId);
    }

    [Theory]
    [InlineData("OP")]
    [InlineData("Lab")]
    [InlineData("Pharmacy")]
    public async Task Worker_CancellationRecovery_RecoversAcrossAllDepartments_AndUnblocksManualCashAndFreshQr(string billingType)
    {
        const decimal amount = 320.50m;
        var patchCount = 0;

        using var fixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: false, cancellationMinAgeMinutes: 0),
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Patch)
                {
                    Interlocked.Increment(ref patchCount);
                    return OrderJsonResponse("err", amount, "ACTIVE");
                }
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^2];
                    return StubHttpMessageHandler.Json(new[]
                    {
                        new
                        {
                            cf_payment_id = $"cf_pay_drop_{ordId}",
                            order_id = ordId,
                            payment_amount = amount,
                            payment_currency = "INR",
                            payment_status = "USER_DROPPED"
                        }
                    });
                }
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, amount, "TERMINATED");
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(
            db, suffix: $"WRK-{billingType}", amount: amount, billingType: billingType);
        var cred = SeedHospitalMerchant(db, fixture, hosp.Id, appId: $"CF_{billingType}");
        var order = SeedOrder(db, hosp, branch, patient, bill, cred, amount,
            status: "TerminationRequested", createdAt: DateTime.UtcNow.AddMinutes(-5));

        // 1. When CancellationRecoveryEnabled = false, worker must NOT mutate TerminationRequested orders.
        var workerDisabled = scope.ServiceProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();
        await workerDisabled.RunIterationAsync(CancellationToken.None);
        Assert.Equal("TerminationRequested",
            (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);

        // 2. While popup is closed and manual Cash is attempted before release -> blocked (409).
        var staffRole = billingType == "Pharmacy" ? "Pharmacist" : "Receptionist";
        var staffUser = TestCmsFixture.MakeUser(610, staffRole, hosp.Id, branch.Id);
        var billCtrl = TestCmsFixture.CreateBillingController(scope.ServiceProvider, staffUser);
        var blockedCash = await billCtrl.UpdatePayment(bill.Id, new PatientPortalPaymentDto
        {
            PaymentMode = "Cash",
            Amount = amount,
            ReferenceNumber = "Counter Cash Blocked"
        });
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(blockedCash));

        // 3. With explicit CancellationRecoveryEnabled = true, background worker recovers unpaid TERMINATED order.
        var enabledConfig = new ConfigurationBuilder()
            .AddConfiguration(fixture.Configuration)
            .AddInMemoryCollection(WorkerConfig(cancellationRecoveryEnabled: true, cancellationMinAgeMinutes: 0))
            .Build();
        var workerEnabled = new HospitalReconciliationDiscoveryWorker(
            scope.ServiceProvider.GetRequiredService<IServiceScopeFactory>(),
            enabledConfig,
            scope.ServiceProvider.GetRequiredService<ILogger<HospitalReconciliationDiscoveryWorker>>(),
            fixture.HostEnvironment);

        await workerEnabled.RunIterationAsync(CancellationToken.None);

        var updatedOrder = await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id);
        Assert.Equal("Cancelled", updatedOrder.Status);
        Assert.Equal(0, patchCount);

        var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, staffUser);
        var afterOrders = await payCtrl.GetBillingOrders(bill.Id, CancellationToken.None);
        Assert.Equal(amount, TestCmsFixture.JsonBodyOf(afterOrders).GetProperty("availableAmount").GetDecimal());

        // 4. Manual Cash payment succeeds once background cancellation releases reservation.
        var cashOk = await billCtrl.UpdatePayment(bill.Id, new PatientPortalPaymentDto
        {
            PaymentMode = "Cash",
            Amount = amount,
            ReferenceNumber = "Counter Cash After Release"
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(cashOk));
        Assert.Equal("Paid", (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == bill.Id)).Status);
    }

    [Fact]
    public async Task Worker_RetainsReservation_WhenRemoteStillTerminationRequested_AndRecoversOnSubsequentIteration()
    {
        const decimal amount = 250m;
        var remoteOrderStatus = "TERMINATION_REQUESTED";
        var patchCount = 0;

        using var fixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: true, cancellationMinAgeMinutes: 0),
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Patch)
                {
                    Interlocked.Increment(ref patchCount);
                    return OrderJsonResponse("err", amount, remoteOrderStatus);
                }
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                    return StubHttpMessageHandler.Json(Array.Empty<object>());
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, amount, remoteOrderStatus);
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, suffix: "TERMWAIT", amount: amount);
        var cred = SeedHospitalMerchant(db, fixture, hosp.Id);
        var order = SeedOrder(db, hosp, branch, patient, bill, cred, amount,
            status: "TerminationRequested", createdAt: DateTime.UtcNow.AddMinutes(-5));

        var worker = scope.ServiceProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();

        // Iteration 1: gateway still TERMINATION_REQUESTED -> retains reservation, no PATCH.
        await worker.RunIterationAsync(CancellationToken.None);
        Assert.Equal("TerminationRequested",
            (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);
        Assert.Equal(0, patchCount);

        // Cashfree finishes transitioning to TERMINATED -> Iteration 2 releases cleanly.
        remoteOrderStatus = "TERMINATED";
        await worker.RunIterationAsync(CancellationToken.None);
        Assert.Equal("Cancelled",
            (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);
        Assert.Equal(0, patchCount);
    }

    [Theory]
    [InlineData("INCOMPLETE")]
    [InlineData("PENDING")]
    [InlineData("FLAGGED")]
    [InlineData("UNKNOWN_GATEWAY_STATUS")]
    public async Task Worker_AndController_RetainReservation_WhenRemoteTerminatedHasUnresolvedPaymentAttempt(string paymentStatus)
    {
        const decimal amount = 180m;
        using var fixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: true, cancellationMinAgeMinutes: 0),
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^2];
                    return StubHttpMessageHandler.Json(new[]
                    {
                        new
                        {
                            cf_payment_id = $"cf_pay_unres_{ordId}",
                            order_id = ordId,
                            payment_amount = amount,
                            payment_currency = "INR",
                            payment_status = paymentStatus
                        }
                    });
                }
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, amount, "TERMINATED");
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, suffix: $"UNRES-{paymentStatus}", amount: amount);
        var cred = SeedHospitalMerchant(db, fixture, hosp.Id);
        var order = SeedOrder(db, hosp, branch, patient, bill, cred, amount,
            status: "TerminationRequested", createdAt: DateTime.UtcNow.AddMinutes(-5));

        var worker = scope.ServiceProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();
        await worker.RunIterationAsync(CancellationToken.None);

        Assert.Equal("TerminationRequested",
            (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);

        var recep = TestCmsFixture.MakeUser(620, "Receptionist", hosp.Id, branch.Id);
        var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, recep);
        var cancelRes = await payCtrl.CancelOrder(order.LocalOrderId, CancellationToken.None);
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(cancelRes));
        Assert.True(TestCmsFixture.JsonBodyOf(cancelRes).GetProperty("requiresReconciliation").GetBoolean());
        Assert.False(TestCmsFixture.JsonBodyOf(cancelRes).GetProperty("reservationReleased").GetBoolean());
        Assert.False(TestCmsFixture.JsonBodyOf(cancelRes).GetProperty("canRetryPayment").GetBoolean());
    }

    [Theory]
    [InlineData("404")]
    [InlineData("timeout")]
    [InlineData("cf_order_mismatch")]
    [InlineData("unknown_order_status")]
    public async Task TerminationRequested_RetainsReservation_On404TimeoutMismatchOrUnknownStatus(string failureMode)
    {
        const decimal amount = 199m;
        using var fixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: true, cancellationMinAgeMinutes: 0),
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                    return StubHttpMessageHandler.Json(Array.Empty<object>());

                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return failureMode switch
                    {
                        "404" => StubHttpMessageHandler.Json(new { message = "Order not found" }, HttpStatusCode.NotFound),
                        "timeout" => throw new HttpRequestException("Simulated upstream timeout"),
                        "cf_order_mismatch" => OrderJsonResponse(ordId, amount, "TERMINATED", cfOrderId: "cf_WRONG_OTHER_ORDER"),
                        _ => OrderJsonResponse(ordId, amount, "WEIRD_STATUS")
                    };
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, suffix: $"FAIL-{failureMode}", amount: amount);
        var cred = SeedHospitalMerchant(db, fixture, hosp.Id);
        var order = SeedOrder(db, hosp, branch, patient, bill, cred, amount,
            status: "TerminationRequested", createdAt: DateTime.UtcNow.AddMinutes(-5));

        var worker = scope.ServiceProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();
        await worker.RunIterationAsync(CancellationToken.None);

        Assert.Equal("TerminationRequested",
            (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);

        var recep = TestCmsFixture.MakeUser(625, "Receptionist", hosp.Id, branch.Id);
        var qrCtrl = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, recep);
        var recRes = await qrCtrl.ReconcileQrOrder(order.LocalOrderId,
            scope.ServiceProvider.GetRequiredService<HospitalCashfreeGatewayService>(),
            scope.ServiceProvider.GetRequiredService<HospitalPaymentAllocationService>(),
            scope.ServiceProvider.GetRequiredService<ILogger<HospitalPaymentQrsController>>(),
            waitForPayment: false, CancellationToken.None);

        var expectedHttpStatus = failureMode switch
        {
            "404" => 422,
            "unknown_order_status" => 200,
            _ => 502
        };
        Assert.Equal(expectedHttpStatus, TestCmsFixture.StatusCodeOf(recRes));
        var recJson = TestCmsFixture.JsonBodyOf(recRes);
        Assert.True(recJson.GetProperty("requiresReconciliation").GetBoolean());
        Assert.False(recJson.GetProperty("reservationReleased").GetBoolean());
        Assert.False(recJson.GetProperty("canRetryPayment").GetBoolean());
        Assert.False(recJson.GetProperty("canCancelOrder").GetBoolean());
        Assert.Equal("TerminationRequested",
            (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);
    }

    [Fact]
    public async Task Worker_AllocatesPaidTerminationRequestedOrder_OnlyWhenAutomaticAllocationEnabled()
    {
        const decimal amount = 400m;
        const string gwPaymentId = "cf_pay_during_term_400";

        using var fixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: true, autoAllocationEnabled: false, cancellationMinAgeMinutes: 0),
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Get && path.EndsWith($"/payments/{gwPaymentId}", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^3];
                    return StubHttpMessageHandler.Json(new
                    {
                        cf_payment_id = gwPaymentId,
                        order_id = ordId,
                        payment_amount = amount,
                        payment_currency = "INR",
                        payment_status = "SUCCESS"
                    });
                }
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^2];
                    return StubHttpMessageHandler.Json(new[]
                    {
                        new
                        {
                            cf_payment_id = gwPaymentId,
                            order_id = ordId,
                            payment_amount = amount,
                            payment_currency = "INR",
                            payment_status = "SUCCESS"
                        }
                    });
                }
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, amount, "PAID", amountPaid: amount);
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, suffix: "PAIDTERM", amount: amount);
        var cred = SeedHospitalMerchant(db, fixture, hosp.Id);
        var order = SeedOrder(db, hosp, branch, patient, bill, cred, amount,
            status: "TerminationRequested", createdAt: DateTime.UtcNow.AddMinutes(-5));

        // 1. With AutomaticAllocationEnabled = false, discovers without allocating or cancelling.
        var workerDiscoverOnly = scope.ServiceProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();
        await workerDiscoverOnly.RunIterationAsync(CancellationToken.None);
        Assert.Equal("TerminationRequested",
            (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);
        Assert.Equal(0, await db.HospitalPaymentTransactions.CountAsync(t => t.HospitalPaymentOrderId == order.Id));

        // 2. With AutomaticAllocationEnabled = true in DI configuration, executor allocates verified payment once without cancelling.
        using var autoAllocFixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: true, autoAllocationEnabled: true, cancellationMinAgeMinutes: 0),
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Get && path.EndsWith($"/payments/{gwPaymentId}", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^3];
                    return StubHttpMessageHandler.Json(new
                    {
                        cf_payment_id = gwPaymentId,
                        order_id = ordId,
                        payment_amount = amount,
                        payment_currency = "INR",
                        payment_status = "SUCCESS"
                    });
                }
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^2];
                    return StubHttpMessageHandler.Json(new[]
                    {
                        new
                        {
                            cf_payment_id = gwPaymentId,
                            order_id = ordId,
                            payment_amount = amount,
                            payment_currency = "INR",
                            payment_status = "SUCCESS"
                        }
                    });
                }
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, amount, "PAID", amountPaid: amount);
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var autoScope = autoAllocFixture.CreateScope();
        var autoDb = autoScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp2, branch2, patient2, _, _, bill2) = autoAllocFixture.SeedHospitalInvoice(autoDb, suffix: "PAIDALLOC", amount: amount);
        var cred2 = SeedHospitalMerchant(autoDb, autoAllocFixture, hosp2.Id);
        var order2 = SeedOrder(autoDb, hosp2, branch2, patient2, bill2, cred2, amount,
            status: "TerminationRequested", createdAt: DateTime.UtcNow.AddMinutes(-5));

        var workerAutoAlloc = autoScope.ServiceProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();
        await workerAutoAlloc.RunIterationAsync(CancellationToken.None);

        var freshOrder = await autoDb.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order2.Id);
        Assert.Equal("Captured", freshOrder.Status);
        Assert.Equal(gwPaymentId, freshOrder.GatewayPaymentId);
        Assert.Equal("Paid", (await autoDb.Billings.AsNoTracking().SingleAsync(b => b.Id == bill2.Id)).Status);
        Assert.Equal(1, await autoDb.HospitalPaymentTransactions.CountAsync(t => t.HospitalPaymentOrderId == order2.Id));
    }

    [Fact]
    public async Task Worker_CancellationPassIsNotStarvedByPendingOrders_AndRecoversAfterApplicationRestart()
    {
        const decimal amount = 100m;
        var terminatedLocalIds = new HashSet<string>(StringComparer.Ordinal);

        Func<HttpRequestMessage, HttpResponseMessage> responder = req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                return StubHttpMessageHandler.Json(Array.Empty<object>());
            if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
            {
                var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                var status = terminatedLocalIds.Any(id => ordId.Contains(id, StringComparison.Ordinal))
                    ? "TERMINATED"
                    : "ACTIVE";
                return OrderJsonResponse(ordId, amount, status);
            }
            return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
        };

        using var fixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: true, cancellationMinAgeMinutes: 0, minAgeMinutes: 15, batchSize: 3),
            httpResponder: responder);

        string dbConnectionString;
        long restartOrderId;
        using (var scope = fixture.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            dbConnectionString = db.Database.GetConnectionString()!;
            var (_, branch, patient, _, _, billMain) = (0, (Branch)null!, (Patient)null!, 0, 0, (Billing)null!);
            Hospital hosp;
            (hosp, branch, patient, _, _, billMain) = fixture.SeedHospitalInvoice(db, suffix: "STARVE", amount: amount);
            var cred = SeedHospitalMerchant(db, fixture, hosp.Id);

            // Seed 8 older Pending ACTIVE orders on the same hospital/branch ahead in ID order (batchSize = 3!).
            for (var i = 0; i < 8; i++)
            {
                var bPending = new Billing
                {
                    InvoiceNumber = $"BILL-PND-{i}",
                    BillingType = "OP",
                    AppointmentId = billMain.AppointmentId,
                    PatientId = patient.Id,
                    DoctorId = billMain.DoctorId,
                    HospitalId = hosp.Id,
                    BranchId = branch.Id,
                    SubTotal = amount,
                    TotalAmount = amount,
                    Status = "Pending",
                    CreatedAt = DateTime.UtcNow.AddHours(-2)
                };
                db.Billings.Add(bPending);
                await db.SaveChangesAsync();
                SeedOrder(db, hosp, branch, patient, bPending, cred, amount,
                    status: "Pending", createdAt: DateTime.UtcNow.AddHours(-2));
            }

            // Seed 1 fresh TerminationRequested order after all 8 Pending orders.
            var starvedCheckOrder = SeedOrder(db, hosp, branch, patient, billMain, cred, amount,
                status: "TerminationRequested", createdAt: DateTime.UtcNow.AddMinutes(-1));
            terminatedLocalIds.Add(starvedCheckOrder.LocalOrderId);

            // Pass 1 dedicated cancellation recovery recovers it in 1 iteration despite BatchSize=3 & 8 old Pending rows!
            var worker = scope.ServiceProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();
            await worker.RunIterationAsync(CancellationToken.None);
            Assert.Equal("Cancelled",
                (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == starvedCheckOrder.Id)).Status);

            // Seed a second TerminationRequested order before simulated application restart.
            var bill2 = new Billing
            {
                InvoiceNumber = "BILL-RESTART-2",
                BillingType = "Lab",
                AppointmentId = billMain.AppointmentId,
                PatientId = patient.Id,
                DoctorId = billMain.DoctorId,
                HospitalId = hosp.Id,
                BranchId = branch.Id,
                SubTotal = amount,
                TotalAmount = amount,
                Status = "Pending",
                CreatedAt = DateTime.UtcNow.AddMinutes(-3)
            };
            db.Billings.Add(bill2);
            await db.SaveChangesAsync();
            var orderBeforeRestart = SeedOrder(db, hosp, branch, patient, bill2, cred, amount,
                status: "TerminationRequested", createdAt: DateTime.UtcNow.AddMinutes(-3));
            restartOrderId = orderBeforeRestart.Id;
            terminatedLocalIds.Add(orderBeforeRestart.LocalOrderId);
        }

        // Simulate full application restart with a fresh DI ServiceProvider & fresh worker instance on the same database.
        var restartServices = new ServiceCollection();
        restartServices.AddSingleton(fixture.Configuration);
        restartServices.AddSingleton(fixture.HostEnvironment);
        restartServices.AddSingleton<IDataProtectionProvider>(fixture.DataProtection);
        restartServices.AddSingleton(fixture.CredentialStore);
        restartServices.AddSingleton(fixture.CredentialStoreService);
        restartServices.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(new StubHttpMessageHandler(responder)));
        restartServices.AddLogging(b => b.AddProvider(fixture.LoggerProvider));
        restartServices.AddDbContext<AppDbContext>(options =>
            options.UseSqlite(dbConnectionString)
                   .ReplaceService<IModelCustomizer, SqliteDecimalSumModelCustomizer>()
                   .AddInterceptors(new MySqlForUpdateStripperInterceptor()));
        restartServices.AddScoped<PaymentMerchantRouter>();
        restartServices.AddScoped<HospitalCashfreeGatewayService>();
        restartServices.AddScoped<HospitalPaymentOrderService>();
        restartServices.AddScoped<HospitalPaymentAllocationService>();
        restartServices.AddScoped<HospitalPaymentRecoveryLockService>();
        restartServices.AddScoped<HospitalPaymentRecoveryService>();
        restartServices.AddScoped<HospitalPaymentRecoveryExecutor>();
        restartServices.AddSingleton<HospitalReconciliationDiscoveryWorker>();

        using var restartedProvider = restartServices.BuildServiceProvider();
        var restartedWorker = restartedProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();
        await restartedWorker.RunIterationAsync(CancellationToken.None);

        using var verifyScope = restartedProvider.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("Cancelled",
            (await verifyDb.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == restartOrderId)).Status);
    }

    [Fact]
    public async Task Concurrent_WorkerAndFrontendReconciliation_AndRepeatedCancellation_AreIdempotentAndSafe()
    {
        const decimal amount = 140m;
        using var fixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: true, cancellationMinAgeMinutes: 0),
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                    return StubHttpMessageHandler.Json(Array.Empty<object>());
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, amount, "TERMINATED");
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, suffix: "CONC", amount: amount);
        var cred = SeedHospitalMerchant(db, fixture, hosp.Id);
        var order = SeedOrder(db, hosp, branch, patient, bill, cred, amount,
            status: "TerminationRequested", createdAt: DateTime.UtcNow.AddMinutes(-5));

        var recep = TestCmsFixture.MakeUser(630, "Receptionist", hosp.Id, branch.Id);
        var worker = scope.ServiceProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();

        // Concurrent worker pass + UI Verify + UI ReconcileQrOrder
        var taskWorker = worker.RunIterationAsync(CancellationToken.None);
        var taskVerify = Task.Run(async () =>
        {
            using var s = fixture.CreateScope();
            var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(s.ServiceProvider, recep);
            return await payCtrl.Verify(new HospitalPaymentsController.VerifyCashfreePaymentRequest
            {
                LocalOrderId = order.LocalOrderId
            }, CancellationToken.None);
        });
        var taskReconcile = Task.Run(async () =>
        {
            using var s = fixture.CreateScope();
            var qrCtrl = TestCmsFixture.CreateHospitalPaymentQrsController(s.ServiceProvider, recep);
            return await qrCtrl.ReconcileQrOrder(
                order.LocalOrderId,
                s.ServiceProvider.GetRequiredService<HospitalCashfreeGatewayService>(),
                s.ServiceProvider.GetRequiredService<HospitalPaymentAllocationService>(),
                s.ServiceProvider.GetRequiredService<ILogger<HospitalPaymentQrsController>>(),
                waitForPayment: false,
                CancellationToken.None);
        });

        await Task.WhenAll(taskWorker, taskVerify, taskReconcile);

        Assert.Equal("Cancelled",
            (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status);

        // Repeat cancellation / verify / reconcile after Cancelled -> idempotent 200 Cancelled.
        var payCtrl2 = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, recep);
        var repeatCancel = await payCtrl2.CancelOrder(order.LocalOrderId, CancellationToken.None);
        var repeatVerify = await payCtrl2.Verify(new HospitalPaymentsController.VerifyCashfreePaymentRequest
        {
            LocalOrderId = order.LocalOrderId
        }, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(repeatCancel));
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(repeatVerify));
        Assert.Equal("Cancelled", TestCmsFixture.JsonBodyOf(repeatCancel).GetProperty("status").GetString());
        Assert.True(TestCmsFixture.JsonBodyOf(repeatCancel).GetProperty("reservationReleased").GetBoolean());
        Assert.True(TestCmsFixture.JsonBodyOf(repeatVerify).GetProperty("reservationReleaseConfirmed").GetBoolean());
    }

    [Fact]
    public async Task MultipleReservationsOnOneInvoice_ComputesCanRetryPaymentFromRefreshedAvailableBalance()
    {
        using var fixture = new TestCmsFixture(
            "Live",
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                    return StubHttpMessageHandler.Json(Array.Empty<object>());
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, 100m, "TERMINATED");
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, suffix: "MULTI", amount: 200m);
        var cred = SeedHospitalMerchant(db, fixture, hosp.Id);

        // Order A (₹100) + Order B (₹200) -> cancelling Order A still leaves Order B reserving ₹200 (available = 0)!
        var orderA = SeedOrder(db, hosp, branch, patient, bill, cred, 100m, status: "TerminationRequested");
        var orderB = SeedOrder(db, hosp, branch, patient, bill, cred, 200m, status: "Pending");

        var recep = TestCmsFixture.MakeUser(640, "Receptionist", hosp.Id, branch.Id);
        var qrCtrl = TestCmsFixture.CreateHospitalPaymentQrsController(scope.ServiceProvider, recep);
        var payCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, recep);

        var recA = await qrCtrl.ReconcileQrOrder(orderA.LocalOrderId,
            scope.ServiceProvider.GetRequiredService<HospitalCashfreeGatewayService>(),
            scope.ServiceProvider.GetRequiredService<HospitalPaymentAllocationService>(),
            scope.ServiceProvider.GetRequiredService<ILogger<HospitalPaymentQrsController>>(),
            waitForPayment: false, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(recA));
        var jsonA = TestCmsFixture.JsonBodyOf(recA);
        Assert.Equal("Cancelled", jsonA.GetProperty("status").GetString());
        Assert.True(jsonA.GetProperty("reservationReleased").GetBoolean());
        Assert.False(jsonA.GetProperty("canRetryPayment").GetBoolean()); // Order B still reserves all ₹200!
        Assert.Equal(0m, jsonA.GetProperty("availableAmount").GetDecimal());

        // Now test ₹80 second order on another bill for the SAME hospital/branch/patient: cancelling Order C (₹100) frees ₹120 => canRetryPayment = true!
        var bill2 = new Billing
        {
            InvoiceNumber = "BILL-MULTI-2",
            BillingType = "OP",
            AppointmentId = bill.AppointmentId,
            PatientId = patient.Id,
            DoctorId = bill.DoctorId,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            SubTotal = 200m,
            TotalAmount = 200m,
            Status = "Pending",
            CreatedAt = DateTime.UtcNow
        };
        db.Billings.Add(bill2);
        await db.SaveChangesAsync();
        var orderC = SeedOrder(db, hosp, branch, patient, bill2, cred, 100m, status: "TerminationRequested");
        SeedOrder(db, hosp, branch, patient, bill2, cred, 80m, status: "Pending");

        var cancelC = await payCtrl.CancelOrder(orderC.LocalOrderId, CancellationToken.None);
        Assert.IsType<OkObjectResult>(cancelC);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(cancelC));
        var jsonC = TestCmsFixture.JsonBodyOf(cancelC);
        Assert.True(jsonC.GetProperty("reservationReleased").GetBoolean());
        Assert.True(jsonC.GetProperty("canRetryPayment").GetBoolean());
        Assert.Equal(120m, jsonC.GetProperty("availableAmount").GetDecimal());

        _ = orderB;
    }

    [Fact]
    public async Task GatewayGetRequests_IncludeNoCacheDirectives_AndLogStructuredDiagnosticsWithoutSecrets()
    {
        var seenGetHeaders = new ConcurrentQueue<(string Path, string? CacheControl, string? Pragma)>();
        var infoLogger = new CapturingInfoLogger<HospitalCashfreeGatewayService>();

        using var fixture = new TestCmsFixture(
            "Live",
            httpResponder: req =>
            {
                if (req.Method == HttpMethod.Get)
                {
                    seenGetHeaders.Enqueue((
                        req.RequestUri?.AbsolutePath ?? "",
                        req.Headers.CacheControl?.ToString(),
                        string.Join(",", req.Headers.Pragma)));
                }
                var path = req.RequestUri?.AbsolutePath ?? "";
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^2];
                    return StubHttpMessageHandler.Json(new[]
                    {
                        new
                        {
                            cf_payment_id = "cf_pay_diag_1",
                            order_id = ordId,
                            payment_amount = 75m,
                            payment_currency = "INR",
                            payment_status = "USER_DROPPED"
                        }
                    }, HttpStatusCode.OK, new Dictionary<string, string> { ["x-request-id"] = "cf_req_payments_diag" });
                }
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    return OrderJsonResponse(ordId, 75m, "TERMINATED", requestId: "cf_req_order_diag");
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, _, _, _, _, _) = fixture.SeedHospitalInvoice(db, suffix: "DIAG", amount: 75m);
        var cred = SeedHospitalMerchant(db, fixture, hosp.Id, appId: "CF_APP_DIAG_XYZ", secret: "cfsk_DIAG_SUPER_SECRET_KEY");

        var gateway = new HospitalCashfreeGatewayService(
            scope.ServiceProvider.GetRequiredService<IHttpClientFactory>(),
            db,
            fixture.CredentialStore,
            fixture.Configuration,
            infoLogger);

        var inspection = await gateway.InspectOrderRecoveryAsync(
            hosp.Id, "Live", "hosp_diag_order_1", 75m, cred.Id, CancellationToken.None, expectedCfOrderId: "cf_hosp_diag_order_1");

        Assert.Equal(HospitalCashfreeGatewayService.OrderRecoveryState.TerminatedOrExpiredUnpaid, inspection.State);
        Assert.Equal(2, seenGetHeaders.Count);
        foreach (var (_, cacheControl, pragma) in seenGetHeaders)
        {
            Assert.Contains("no-cache", cacheControl ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Contains("no-store", cacheControl ?? "", StringComparison.OrdinalIgnoreCase);
            Assert.Contains("no-cache", pragma ?? "", StringComparison.OrdinalIgnoreCase);
        }

        var logs = string.Join(Environment.NewLine, infoLogger.Entries);
        Assert.Contains("GatewayOrderStatus=TERMINATED", logs);
        Assert.Contains("PaymentAttemptStatuses=USER_DROPPED", logs);
        Assert.Contains("RequestReference=cf_req_order_diag", logs);
        Assert.Contains("RequestReference=cf_req_payments_diag", logs);
        Assert.Contains($"CredentialId={cred.Id}", logs);
        Assert.Contains("Mode=Live", logs);
        Assert.Contains("ApiVersion=2023-08-01", logs);
        Assert.Contains("LookupTimestampUtc=", logs);

        // Must never log API secrets, session tokens, or customer PII.
        Assert.DoesNotContain("cfsk_DIAG_SUPER_SECRET_KEY", logs);
        Assert.DoesNotContain("CF_APP_DIAG_XYZ", logs);
        Assert.DoesNotContain("session_secret_token_", logs);
        Assert.DoesNotContain("9998887776", logs);
        Assert.DoesNotContain("patient@example.com", logs);
    }

    [Fact]
    public async Task Worker_EnforcesHospitalAndBranchIsolation_AndPreservesCmsSubscriptions()
    {
        var seenAppIdsByOrder = new ConcurrentDictionary<string, string>();
        using var fixture = new TestCmsFixture(
            "Live",
            extraConfig: WorkerConfig(cancellationRecoveryEnabled: true, cancellationMinAgeMinutes: 0),
            httpResponder: req =>
            {
                var path = req.RequestUri?.AbsolutePath ?? "";
                var clientId = req.Headers.TryGetValues("x-client-id", out var vals) ? vals.FirstOrDefault() ?? "" : "";
                if (req.Method == HttpMethod.Get && path.EndsWith("/payments", StringComparison.OrdinalIgnoreCase))
                    return StubHttpMessageHandler.Json(Array.Empty<object>());
                if (req.Method == HttpMethod.Get && path.Contains("/orders/", StringComparison.OrdinalIgnoreCase))
                {
                    var ordId = path.Split('/', StringSplitOptions.RemoveEmptyEntries)[^1];
                    seenAppIdsByOrder[ordId] = clientId;
                    return OrderJsonResponse(ordId, 110m, "TERMINATED");
                }
                if (req.Method == HttpMethod.Post && path.EndsWith("/orders", StringComparison.OrdinalIgnoreCase))
                {
                    var body = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    var ordId = JsonDocument.Parse(body).RootElement.GetProperty("order_id").GetString()!;
                    var amt = JsonDocument.Parse(body).RootElement.GetProperty("order_amount").GetDecimal();
                    return OrderJsonResponse(ordId, amt, "ACTIVE");
                }
                return StubHttpMessageHandler.Json(new { }, HttpStatusCode.NotFound);
            });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var (hosp1, br1, pat1, _, _, bill1) = fixture.SeedHospitalInvoice(db, suffix: "ISO1", amount: 110m);
        var (cmsCred, cred1) = fixture.SeedSharedCredentials(db, hosp1.Id, appId: "CF_APP_H1", secretKey: "cfsk_h1_secret_123456");

        var (hosp2, br2, pat2, _, _, bill2) = fixture.SeedHospitalInvoice(db, suffix: "ISO2", amount: 110m);
        var cred2 = SeedHospitalMerchant(db, fixture, hosp2.Id, appId: "CF_APP_H2", secret: "cfsk_h2_secret_123456");

        var order1 = SeedOrder(db, hosp1, br1, pat1, bill1, cred1, 110m, status: "TerminationRequested");
        var order2 = SeedOrder(db, hosp2, br2, pat2, bill2, cred2, 110m, status: "TerminationRequested");

        var worker = scope.ServiceProvider.GetRequiredService<HospitalReconciliationDiscoveryWorker>();
        await worker.RunIterationAsync(CancellationToken.None);

        Assert.Equal("CF_APP_H1", seenAppIdsByOrder[order1.GatewayOrderId!]);
        Assert.Equal("CF_APP_H2", seenAppIdsByOrder[order2.GatewayOrderId!]);
        Assert.Equal("Cancelled", (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order1.Id)).Status);
        Assert.Equal("Cancelled", (await db.HospitalPaymentOrders.AsNoTracking().SingleAsync(o => o.Id == order2.Id)).Status);

        // Cross-branch & cross-hospital API calls stay blocked.
        var otherBranch = new Branch { HospitalId = hosp1.Id, Name = "Other Br", Phone = "9000000099", IsActive = true };
        db.Branches.Add(otherBranch);
        await db.SaveChangesAsync();
        var recepOtherBranch = TestCmsFixture.MakeUser(701, "Receptionist", hosp1.Id, otherBranch.Id);
        var payOtherBranch = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, recepOtherBranch);
        Assert.IsType<ForbidResult>(await payOtherBranch.GetOrderStatus(order1.LocalOrderId));

        // Existing CMS owner subscription flow remains unaffected.
        var cmsAdmin = new User
        {
            Name = "CMS Admin",
            Email = "cms-iso@pulseleef.com",
            MobileNumber = "9876500001",
            Role = "Admin",
            HospitalId = hosp1.Id,
            IsActive = true,
            EmailVerified = true,
            MustChangePassword = false
        };
        db.Users.Add(cmsAdmin);
        var plan = new SubscriptionPlan
        {
            Name = "Clinic Pro",
            PlanType = "Standard",
            Price = 7999m,
            DurationMonths = 12,
            IncludesCms = true,
            MaxBranches = 5,
            DailyAppointmentLimit = 200,
            IsActive = true
        };
        db.SubscriptionPlans.Add(plan);
        await db.SaveChangesAsync();

        var purchase = new SubscriptionPurchase
        {
            Name = cmsAdmin.Name,
            Email = cmsAdmin.Email!,
            MobileNumber = cmsAdmin.MobileNumber,
            HospitalId = hosp1.Id,
            AdminUserId = cmsAdmin.Id,
            SubscriptionPlanId = plan.Id,
            Amount = 7999m,
            PurchaseType = "Initial",
            PurchasedDurationMonths = 12,
            PurchasedIncludesCms = true,
            PurchasedMaxBranches = 5,
            PurchasedDailyAppointmentLimit = 200,
            PaymentMethod = "Cashfree",
            PaymentStatus = "Pending",
            AdminCreationStatus = "Created",
            CreatedAt = DateTime.UtcNow
        };
        db.SubscriptionPurchases.Add(purchase);
        await db.SaveChangesAsync();

        _ = cmsCred;
        var cmsCtrl = TestCmsFixture.CreateCmsCashfreeController(
            scope.ServiceProvider, TestCmsFixture.MakeUser(cmsAdmin.Id, "Admin", hosp1.Id, email: cmsAdmin.Email!));
        var cmsOrderRes = await cmsCtrl.CreateOrder(purchase.Id);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(cmsOrderRes));
    }
}
