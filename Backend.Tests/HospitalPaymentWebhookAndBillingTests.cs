using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.DTOs;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AuthDemo.Tests;

public sealed class HospitalPaymentWebhookAndBillingTests
{
    private const string HospSecret = "cfsk_hosp_webhook_secret_555666";

    [Fact]
    public async Task HospitalInvoiceAndAppointmentPaymentWebhook_AllocatesPaymentAndUpdatesAppointment()
    {
        const string gatewayOrderId = "hosp-ord-appt-101";
        const string gatewayPaymentId = "cf_pay_hosp_101";
        const decimal amount = 300m;

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith($"/orders/{gatewayOrderId}"))
                return StubHttpMessageHandler.Json(new
                {
                    cf_order_id = "cf_ord_hosp_101",
                    order_id = gatewayOrderId,
                    order_amount = amount,
                    order_currency = "INR",
                    order_status = "PAID"
                });
            if (path.EndsWith($"/orders/{gatewayOrderId}/payments"))
                return StubHttpMessageHandler.Json(new[]
                {
                    new
                    {
                        cf_payment_id = gatewayPaymentId,
                        order_id = gatewayOrderId,
                        payment_amount = amount,
                        payment_currency = "INR",
                        payment_status = "SUCCESS"
                    }
                });
            if (path.EndsWith($"/orders/{gatewayOrderId}/payments/{gatewayPaymentId}"))
                return StubHttpMessageHandler.Json(new
                {
                    cf_payment_id = gatewayPaymentId,
                    order_id = gatewayOrderId,
                    payment_amount = amount,
                    payment_currency = "INR",
                    payment_status = "SUCCESS"
                });
            return StubHttpMessageHandler.Json(new { }, System.Net.HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, appt, bill) = fixture.SeedHospitalInvoice(db, amount: amount);
        var (_, hospCred) = fixture.SeedSharedCredentials(db, hosp.Id, secretKey: HospSecret);

        var localOrderId = Guid.NewGuid().ToString("N");
        db.HospitalPaymentOrders.Add(new HospitalPaymentOrder
        {
            LocalOrderId = localOrderId,
            HospitalId = hosp.Id,
            BillingId = bill.Id,
            BranchId = branch.Id,
            PatientId = patient.Id,
            Amount = amount,
            Currency = "INR",
            Mode = "Live",
            CashfreeCredentialId = hospCred.Id,
            GatewayOrderId = gatewayOrderId,
            CfOrderId = "cf_ord_hosp_101",
            Status = "Pending",
            IdempotencyKey = "hosp_appt_idem_1",
            ExpiresAt = DateTime.UtcNow.AddMinutes(30)
        });
        db.PatientAppointmentPayments.Add(new PatientAppointmentPayment
        {
            AppointmentId = appt.Id,
            PatientId = patient.Id,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            BillingId = bill.Id,
            Amount = amount,
            Currency = "INR",
            Mode = "Live",
            LocalOrderId = localOrderId,
            HospitalLocalOrderId = localOrderId,
            Provider = "Cashfree",
            CashfreeCredentialId = hospCred.Id,
            GatewayOrderId = gatewayOrderId,
            Status = PatientAppointmentPayment.StatusPending
        });
        db.SaveChanges();

        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var raw = JsonSerializer.Serialize(new
        {
            event_type = "PAYMENT_SUCCESS_WEBHOOK",
            data = new
            {
                order = new { order_id = gatewayOrderId, order_amount = amount, order_currency = "INR" },
                payment = new { cf_payment_id = gatewayPaymentId, payment_status = "SUCCESS", payment_amount = amount, payment_currency = "INR" }
            }
        });
        var sig = TestCmsFixture.SignWebhook(HospSecret, raw, ts);

        var ctrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider);
        ctrl.ControllerContext.HttpContext = TestCmsFixture.BuildWebhookHttpContext(raw, sig, ts.ToString());
        var linkSvc = scope.ServiceProvider.GetRequiredService<HospitalPaymentLinkService>();
        var whSvc = scope.ServiceProvider.GetRequiredService<HospitalPaymentWebhookService>();

        var res = await ctrl.Webhook("Live", linkSvc, whSvc, CancellationToken.None);
        Assert.True(TestCmsFixture.StatusCodeOf(res) == 200, $"Expected 200, got {TestCmsFixture.StatusCodeOf(res)}: {TestCmsFixture.JsonBodyOf(res)}\nLOGS:\n{fixture.DumpLogs()}");

        var updatedBill = await db.Billings.AsNoTracking().SingleAsync(b => b.Id == bill.Id);
        Assert.Equal("Paid", updatedBill.Status);

        var updatedAppt = await db.Appointments.AsNoTracking().SingleAsync(a => a.Id == appt.Id);
        Assert.Equal("Paid", updatedAppt.PaymentStatus);

        Assert.Equal(1, await db.HospitalPaymentTransactions.AsNoTracking().CountAsync(x => x.BillingId == bill.Id && x.Status == "Captured"));
        Assert.Equal(1, await db.BillingPaymentTransactions.AsNoTracking().CountAsync(x => x.BillingId == bill.Id && x.Status == "Paid"));

        // Hospital webhook must never modify CMS subscriptions.
        Assert.Equal(0, await db.ClinicSubscriptions.AsNoTracking().CountAsync());
        Assert.Equal(0, await db.SubscriptionPurchases.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task AmountOrCurrencyMismatch_Returns409AndLeavesInvoiceUnpaid()
    {
        const string gatewayOrderId = "hosp-ord-mismatch-202";
        using var fixture = new TestCmsFixture("Live");
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, amount: 500m);
        var (_, hospCred) = fixture.SeedSharedCredentials(db, hosp.Id, secretKey: HospSecret);

        db.HospitalPaymentOrders.Add(new HospitalPaymentOrder
        {
            LocalOrderId = Guid.NewGuid().ToString("N"),
            HospitalId = hosp.Id,
            BillingId = bill.Id,
            BranchId = branch.Id,
            PatientId = patient.Id,
            Amount = 500m,
            Currency = "INR",
            Mode = "Live",
            CashfreeCredentialId = hospCred.Id,
            GatewayOrderId = gatewayOrderId,
            Status = "Pending",
            IdempotencyKey = "hosp_mismatch_idem",
            ExpiresAt = DateTime.UtcNow.AddMinutes(30)
        });
        db.SaveChanges();

        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var badAmountRaw = JsonSerializer.Serialize(new
        {
            type = "PAYMENT_SUCCESS_WEBHOOK",
            data = new
            {
                order = new { order_id = gatewayOrderId, order_amount = 50m, order_currency = "INR" },
                payment = new { cf_payment_id = "cf_bad_amt", payment_status = "SUCCESS", payment_amount = 50m, payment_currency = "INR" }
            }
        });
        var badCurrencyRaw = JsonSerializer.Serialize(new
        {
            type = "PAYMENT_SUCCESS_WEBHOOK",
            data = new
            {
                order = new { order_id = gatewayOrderId, order_amount = 500m, order_currency = "USD" },
                payment = new { cf_payment_id = "cf_bad_ccy", payment_status = "SUCCESS", payment_amount = 500m, payment_currency = "USD" }
            }
        });

        var ctrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider);
        var linkSvc = scope.ServiceProvider.GetRequiredService<HospitalPaymentLinkService>();
        var whSvc = scope.ServiceProvider.GetRequiredService<HospitalPaymentWebhookService>();

        ctrl.ControllerContext.HttpContext = TestCmsFixture.BuildWebhookHttpContext(badAmountRaw, TestCmsFixture.SignWebhook(HospSecret, badAmountRaw, ts), ts.ToString());
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(await ctrl.Webhook("Live", linkSvc, whSvc, CancellationToken.None)));

        ctrl.ControllerContext.HttpContext = TestCmsFixture.BuildWebhookHttpContext(badCurrencyRaw, TestCmsFixture.SignWebhook(HospSecret, badCurrencyRaw, ts), ts.ToString());
        Assert.Equal(409, TestCmsFixture.StatusCodeOf(await ctrl.Webhook("Live", linkSvc, whSvc, CancellationToken.None)));

        Assert.Equal("Pending", (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == bill.Id)).Status);
    }

    [Fact]
    public async Task PartialAndFullRefundWebhooks_ReconcileAndPreserveIdempotency()
    {
        const string gatewayOrderId = "hosp-ord-refund-303";
        const string gatewayPaymentId = "cf_pay_refund_303";
        const string refundId1 = "hosp_ref_part_1";
        const string refundId2 = "hosp_ref_rest_2";
        const string cfRefundId1 = "cf_ref_1";
        const string cfRefundId2 = "cf_ref_2";

        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith($"/orders/{gatewayOrderId}/payments/{gatewayPaymentId}"))
                return StubHttpMessageHandler.Json(new
                {
                    cf_payment_id = gatewayPaymentId,
                    order_id = gatewayOrderId,
                    payment_amount = 100m,
                    payment_currency = "INR",
                    payment_status = "SUCCESS"
                });
            if (path.EndsWith($"/orders/{gatewayOrderId}/refunds/{refundId1}"))
                return StubHttpMessageHandler.Json(new
                {
                    refund_id = refundId1,
                    cf_refund_id = cfRefundId1,
                    order_id = gatewayOrderId,
                    cf_payment_id = gatewayPaymentId,
                    refund_amount = 40m,
                    refund_currency = "INR",
                    refund_status = "SUCCESS"
                });
            if (path.EndsWith($"/orders/{gatewayOrderId}/refunds/{refundId2}"))
                return StubHttpMessageHandler.Json(new
                {
                    refund_id = refundId2,
                    cf_refund_id = cfRefundId2,
                    order_id = gatewayOrderId,
                    cf_payment_id = gatewayPaymentId,
                    refund_amount = 60m,
                    refund_currency = "INR",
                    refund_status = "SUCCESS"
                });
            return StubHttpMessageHandler.Json(new { }, System.Net.HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp, branch, patient, _, _, bill) = fixture.SeedHospitalInvoice(db, amount: 100m);
        bill.Status = "Paid";
        var (_, hospCred) = fixture.SeedSharedCredentials(db, hosp.Id, secretKey: HospSecret);

        var order = new HospitalPaymentOrder
        {
            LocalOrderId = Guid.NewGuid().ToString("N"),
            HospitalId = hosp.Id,
            BillingId = bill.Id,
            BranchId = branch.Id,
            PatientId = patient.Id,
            Amount = 100m,
            Currency = "INR",
            Mode = "Live",
            CashfreeCredentialId = hospCred.Id,
            GatewayOrderId = gatewayOrderId,
            CfOrderId = "cf_ord_refund_303",
            GatewayPaymentId = gatewayPaymentId,
            Status = "Captured",
            IdempotencyKey = "hosp_ref_order_key",
            PaidAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddMinutes(30)
        };
        db.HospitalPaymentOrders.Add(order);
        db.SaveChanges();

        var ledger = new BillingPaymentTransaction
        {
            BillingId = bill.Id,
            HospitalId = hosp.Id,
            BranchId = branch.Id,
            Amount = 100m,
            PaymentMethod = "Cashfree",
            ReferenceNumber = gatewayPaymentId,
            Status = "Paid",
            PaidAt = DateTime.UtcNow
        };
        db.BillingPaymentTransactions.Add(ledger);
        db.SaveChanges();

        var payTx = new HospitalPaymentTransaction
        {
            HospitalPaymentOrderId = order.Id,
            HospitalId = hosp.Id,
            BillingId = bill.Id,
            BillingPaymentTransactionId = ledger.Id,
            GatewayPaymentId = gatewayPaymentId,
            GatewayOrderId = gatewayOrderId,
            PaymentSource = "Order",
            Amount = 100m,
            RefundedAmount = 0m,
            Mode = "Live",
            Status = "Captured"
        };
        db.HospitalPaymentTransactions.Add(payTx);
        db.SaveChanges();

        db.HospitalPaymentRefunds.AddRange(
            new HospitalPaymentRefund
            {
                HospitalPaymentTransactionId = payTx.Id,
                HospitalId = hosp.Id,
                BillingId = bill.Id,
                Provider = "Cashfree",
                CashfreeCredentialId = hospCred.Id,
                Mode = "Live",
                GatewayRefundId = refundId1,
                GatewayOrderId = gatewayOrderId,
                GatewayPaymentId = gatewayPaymentId,
                IdempotencyKey = "ref_key_1",
                GatewayIdempotencyKey = Guid.NewGuid(),
                Amount = 40m,
                Currency = "INR",
                Status = HospitalPaymentRefund.StatusProcessing
            },
            new HospitalPaymentRefund
            {
                HospitalPaymentTransactionId = payTx.Id,
                HospitalId = hosp.Id,
                BillingId = bill.Id,
                Provider = "Cashfree",
                CashfreeCredentialId = hospCred.Id,
                Mode = "Live",
                GatewayRefundId = refundId2,
                GatewayOrderId = gatewayOrderId,
                GatewayPaymentId = gatewayPaymentId,
                IdempotencyKey = "ref_key_2",
                GatewayIdempotencyKey = Guid.NewGuid(),
                Amount = 60m,
                Currency = "INR",
                Status = HospitalPaymentRefund.StatusProcessing
            });
        db.SaveChanges();

        var ctrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider);
        var linkSvc = scope.ServiceProvider.GetRequiredService<HospitalPaymentLinkService>();
        var whSvc = scope.ServiceProvider.GetRequiredService<HospitalPaymentWebhookService>();
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // 1. Partial refund ₹40 via Cashfree 2026-01-01 event_type.
        var partialRaw = JsonSerializer.Serialize(new
        {
            event_type = "REFUND_STATUS_WEBHOOK",
            data = new
            {
                refund = new
                {
                    refund_id = refundId1,
                    cf_refund_id = cfRefundId1,
                    order_id = gatewayOrderId,
                    cf_payment_id = gatewayPaymentId,
                    refund_amount = 40m,
                    refund_currency = "INR",
                    refund_status = "SUCCESS"
                }
            }
        });
        ctrl.ControllerContext.HttpContext = TestCmsFixture.BuildWebhookHttpContext(partialRaw, TestCmsFixture.SignWebhook(HospSecret, partialRaw, ts), ts.ToString());
        var res1 = await ctrl.Webhook("Live", linkSvc, whSvc, CancellationToken.None);
        Assert.True(TestCmsFixture.StatusCodeOf(res1) == 200, $"Expected 200 on partial refund webhook, got {TestCmsFixture.StatusCodeOf(res1)}: {TestCmsFixture.JsonBodyOf(res1)}\nLOGS:\n{fixture.DumpLogs()}");

        var txAfterPartial = await db.HospitalPaymentTransactions.AsNoTracking().SingleAsync(x => x.Id == payTx.Id);
        Assert.Equal(40m, txAfterPartial.RefundedAmount);
        Assert.Equal("PartiallyPaid", (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == bill.Id)).Status);

        // 2. Repeated duplicate partial refund notification must remain idempotent.
        ctrl.ControllerContext.HttpContext = TestCmsFixture.BuildWebhookHttpContext(partialRaw, TestCmsFixture.SignWebhook(HospSecret, partialRaw, ts), ts.ToString());
        var dupRes = await ctrl.Webhook("Live", linkSvc, whSvc, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(dupRes));
        Assert.True(TestCmsFixture.JsonBodyOf(dupRes).GetProperty("duplicate").GetBoolean());
        Assert.Equal(40m, (await db.HospitalPaymentTransactions.AsNoTracking().SingleAsync(x => x.Id == payTx.Id)).RefundedAmount);

        // 3. Remaining ₹60 completes full ₹100 refund.
        var fullRaw = JsonSerializer.Serialize(new
        {
            type = "REFUND_STATUS_WEBHOOK",
            data = new
            {
                refund = new
                {
                    refund_id = refundId2,
                    cf_refund_id = cfRefundId2,
                    order_id = gatewayOrderId,
                    cf_payment_id = gatewayPaymentId,
                    refund_amount = 60m,
                    refund_currency = "INR",
                    refund_status = "SUCCESS"
                }
            }
        });
        ctrl.ControllerContext.HttpContext = TestCmsFixture.BuildWebhookHttpContext(fullRaw, TestCmsFixture.SignWebhook(HospSecret, fullRaw, ts), ts.ToString());
        var res2 = await ctrl.Webhook("Live", linkSvc, whSvc, CancellationToken.None);
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(res2));

        Assert.Equal(100m, (await db.HospitalPaymentTransactions.AsNoTracking().SingleAsync(x => x.Id == payTx.Id)).RefundedAmount);
        Assert.Equal("Pending", (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == bill.Id)).Status);
    }

    [Fact]
    public async Task RepeatedCashCounterNotes_And_BranchIsolation_WorkWithout500OrCrossBranchLeak()
    {
        string? capturedNotifyUrl = null;
        string? createdOrderId = null;
        using var fixture = new TestCmsFixture("Live", httpResponder: req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (req.Method == HttpMethod.Post && path.EndsWith("/orders"))
            {
                var body = JsonDocument.Parse(req.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement;
                capturedNotifyUrl = body.GetProperty("order_meta").GetProperty("notify_url").GetString();
                createdOrderId = body.GetProperty("order_id").GetString()!;
                return StubHttpMessageHandler.Json(new
                {
                    cf_order_id = "cf_pharm_1",
                    order_id = createdOrderId,
                    order_amount = body.GetProperty("order_amount").GetDecimal(),
                    order_currency = "INR",
                    order_status = "ACTIVE",
                    order_expiry_time = DateTime.UtcNow.AddMinutes(30).ToString("O"),
                    payment_session_id = "session_pharm_live_1"
                });
            }
            if (req.Method == HttpMethod.Get && createdOrderId != null && path.EndsWith($"/orders/{createdOrderId}/payments"))
            {
                return StubHttpMessageHandler.Json(Array.Empty<object>());
            }
            if (req.Method == HttpMethod.Get && createdOrderId != null && path.EndsWith($"/orders/{createdOrderId}"))
            {
                return StubHttpMessageHandler.Json(new
                {
                    cf_order_id = "cf_pharm_1",
                    order_id = createdOrderId,
                    order_amount = 120m,
                    order_currency = "INR",
                    order_status = "ACTIVE",
                    order_expiry_time = DateTime.UtcNow.AddMinutes(30).ToString("O"),
                    payment_session_id = "session_pharm_live_1"
                });
            }
            return StubHttpMessageHandler.Json(new { }, System.Net.HttpStatusCode.NotFound);
        });

        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var (hosp1, branch1, patient1, doctor1, appt1, bill1) = fixture.SeedHospitalInvoice(db, suffix: "32", amount: 60.08m, billingType: "Pharmacy");
        var bill2 = new Billing
        {
            InvoiceNumber = "BILL-33",
            BillingType = "Pharmacy",
            AppointmentId = appt1.Id,
            PatientId = patient1.Id,
            DoctorId = doctor1.Id,
            HospitalId = hosp1.Id,
            BranchId = branch1.Id,
            SubTotal = 75.50m,
            TotalAmount = 75.50m,
            Status = "Pending",
            CreatedAt = DateTime.UtcNow
        };
        db.Billings.Add(bill2);
        var otherBranch = new Branch { HospitalId = hosp1.Id, Name = "Other Branch", IsActive = true };
        db.Branches.Add(otherBranch);
        db.SaveChanges();
        var otherBranchId = otherBranch.Id!.Value;

        fixture.SeedSharedCredentials(db, hosp1.Id, secretKey: HospSecret);

        // 1. Consecutive Cash payments with identical default note "Cash received at counter" (BILL-32 scenario).
        var phUser = TestCmsFixture.MakeUser(501, "Pharmacist", hosp1.Id, branch1.Id);
        var billingCtrl = TestCmsFixture.CreateBillingController(scope.ServiceProvider, phUser);

        var cashRes1 = await billingCtrl.UpdatePayment(bill1.Id, new PatientPortalPaymentDto
        {
            PaymentMode = "Cash",
            Amount = 60.08m,
            ReferenceNumber = "Cash received at counter"
        });
        var cashRes2 = await billingCtrl.UpdatePayment(bill2.Id, new PatientPortalPaymentDto
        {
            PaymentMode = "Cash",
            Amount = 75.50m,
            ReferenceNumber = "Cash received at counter"
        });

        Assert.True(TestCmsFixture.StatusCodeOf(cashRes1) == 200, $"Expected 200 on cashRes1, got {TestCmsFixture.StatusCodeOf(cashRes1)}: {TestCmsFixture.JsonBodyOf(cashRes1)}\nLOGS:\n{fixture.DumpLogs()}");
        Assert.True(TestCmsFixture.StatusCodeOf(cashRes2) == 200, $"Expected 200 on cashRes2, got {TestCmsFixture.StatusCodeOf(cashRes2)}: {TestCmsFixture.JsonBodyOf(cashRes2)}\nLOGS:\n{fixture.DumpLogs()}");
        Assert.Equal("Paid", (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == bill1.Id)).Status);
        Assert.Equal("Paid", (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == bill2.Id)).Status);

        // 2. Hospital online order creation on Pharmacy bill #3 sets hospital webhook notify_url and prevents cross-branch access.
        var bill3 = new Billing
        {
            InvoiceNumber = "BILL-34",
            BillingType = "Pharmacy",
            AppointmentId = appt1.Id,
            PatientId = patient1.Id,
            DoctorId = doctor1.Id,
            HospitalId = hosp1.Id,
            BranchId = branch1.Id,
            SubTotal = 120m,
            TotalAmount = 120m,
            Status = "Pending",
            CreatedAt = DateTime.UtcNow
        };
        db.Billings.Add(bill3);
        db.SaveChanges();

        // Cross-branch receptionist must be denied (403 Forbid).
        var wrongBranchUser = TestCmsFixture.MakeUser(502, "Receptionist", hosp1.Id, otherBranchId);
        var deniedCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, wrongBranchUser);
        var deniedRes = await deniedCtrl.CreateOrder(new CreateHospitalPaymentOrderDto
        {
            BillingId = bill3.Id,
            Amount = 120m,
            IdempotencyKey = "denied_branch_key"
        });
        Assert.IsType<Microsoft.AspNetCore.Mvc.ForbidResult>(deniedRes);

        // Authorized pharmacist creates Cashfree order cleanly (and idempotent retry returns 200 instead of 500).
        var okCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, phUser);
        var createRes = await okCtrl.CreateOrder(new CreateHospitalPaymentOrderDto
        {
            BillingId = bill3.Id,
            Amount = 120m,
            IdempotencyKey = "pharm_order_idem_34"
        });
        Assert.True(TestCmsFixture.StatusCodeOf(createRes) == 200, $"Expected 200, got {TestCmsFixture.StatusCodeOf(createRes)}: {TestCmsFixture.JsonBodyOf(createRes)}\nLOGS:\n{fixture.DumpLogs()}");
        Assert.Equal("session_pharm_live_1", TestCmsFixture.JsonBodyOf(createRes).GetProperty("paymentSessionId").GetString());
        Assert.Equal("https://pulseleef.com/api/hospital-payments/webhooks/cashfree/Live", capturedNotifyUrl);

        var replayRes = await okCtrl.CreateOrder(new CreateHospitalPaymentOrderDto
        {
            BillingId = bill3.Id,
            Amount = 120m,
            IdempotencyKey = "pharm_order_idem_34"
        });
        Assert.Equal(200, TestCmsFixture.StatusCodeOf(replayRes));
    }

    [Fact]
    public async Task CrossHospitalIsolation_BlocksOtherHospitalStaffAndMismatchedHospitalCredentials()
    {
        using var fixture = new TestCmsFixture("Live");
        using var scope = fixture.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var (hosp1, branch1, patient1, _, _, bill1) = fixture.SeedHospitalInvoice(db, suffix: "H1", amount: 200m);
        var (hosp2, _, _, _, _, _) = fixture.SeedHospitalInvoice(db, suffix: "H2", amount: 300m);

        var (_, hosp1Cred) = fixture.SeedSharedCredentials(db, hosp1.Id, secretKey: "cfsk_hosp1_secret_only");
        const string hosp2Secret = "cfsk_hosp2_different_secret";
        db.HospitalMerchantSettings.Add(new HospitalMerchantSetting
        {
            HospitalId = hosp2.Id,
            Provider = HospitalMerchantSetting.ProviderCashfree,
            MerchantName = "Hospital 2",
            Mode = "Live",
            IsEnabled = true,
            IsCredentialVerified = true,
            KycStatus = HospitalMerchantSetting.KycApproved
        });
        db.CashfreeMerchantCredentials.Add(new CashfreeMerchantCredential
        {
            Provider = CashfreeMerchantCredential.ProviderCashfree,
            MerchantType = CashfreeMerchantCredential.MerchantTypeHospital,
            HospitalId = hosp2.Id,
            Mode = "Live",
            EncryptedAppId = fixture.CredentialStore.Encrypt("CF_HOSP2"),
            EncryptedSecretKey = fixture.CredentialStore.Encrypt(hosp2Secret),
            Version = 1,
            IsActive = true,
            IsVerified = true,
            CreatedAt = DateTime.UtcNow
        });

        db.HospitalPaymentOrders.Add(new HospitalPaymentOrder
        {
            LocalOrderId = Guid.NewGuid().ToString("N"),
            HospitalId = hosp1.Id,
            BillingId = bill1.Id,
            BranchId = branch1.Id,
            PatientId = patient1.Id,
            Amount = 200m,
            Currency = "INR",
            Mode = "Live",
            CashfreeCredentialId = hosp1Cred.Id,
            GatewayOrderId = "hosp1-isolated-order-1",
            Status = "Pending",
            IdempotencyKey = "hosp1_iso_key",
            ExpiresAt = DateTime.UtcNow.AddMinutes(30)
        });
        db.SaveChanges();

        // 1. Hospital 2 admin cannot create payment order on Hospital 1's bill (404 NotFound).
        var hosp2User = TestCmsFixture.MakeUser(902, "Admin", hosp2.Id);
        var hosp2Ctrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider, hosp2User);
        var crossRes = await hosp2Ctrl.CreateOrder(new CreateHospitalPaymentOrderDto
        {
            BillingId = bill1.Id,
            Amount = 200m,
            IdempotencyKey = "cross_hosp_attempt"
        });
        Assert.Equal(404, TestCmsFixture.StatusCodeOf(crossRes));

        // 2. Webhook signed by Hospital 2's secret targeting Hospital 1's order must be rejected with 401.
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var forgedPayload = JsonSerializer.Serialize(new
        {
            event_type = "PAYMENT_SUCCESS_WEBHOOK",
            data = new
            {
                order = new { order_id = "hosp1-isolated-order-1", order_amount = 200m, order_currency = "INR" },
                payment = new { cf_payment_id = "cf_cross_1", payment_status = "SUCCESS", payment_amount = 200m, payment_currency = "INR" }
            }
        });
        var hosp2Sig = TestCmsFixture.SignWebhook(hosp2Secret, forgedPayload, ts);
        var whCtrl = TestCmsFixture.CreateHospitalPaymentsController(scope.ServiceProvider);
        whCtrl.ControllerContext.HttpContext = TestCmsFixture.BuildWebhookHttpContext(forgedPayload, hosp2Sig, ts.ToString());
        var linkSvc = scope.ServiceProvider.GetRequiredService<HospitalPaymentLinkService>();
        var whSvc = scope.ServiceProvider.GetRequiredService<HospitalPaymentWebhookService>();
        var whRes = await whCtrl.Webhook("Live", linkSvc, whSvc, CancellationToken.None);
        Assert.Equal(401, TestCmsFixture.StatusCodeOf(whRes));
        Assert.Equal("Pending", (await db.Billings.AsNoTracking().SingleAsync(b => b.Id == bill1.Id)).Status);
    }
}
