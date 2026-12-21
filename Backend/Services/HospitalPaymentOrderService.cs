using System;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using AuthDemo.Data;
using AuthDemo.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace AuthDemo.Services;

/// <summary>
/// Creates hospital-specific Cashfree payment orders.
///
/// The caller must authorize access to the billing record
/// before invoking this service.
///
/// This service does not capture payments, reconcile payments,
/// or allocate money to invoices.
/// </summary>
public sealed class HospitalPaymentOrderService
{
    private readonly AppDbContext _db;
    private readonly HospitalCashfreeGatewayService _gateway;
    private readonly ILogger<HospitalPaymentOrderService> _logger;
    private readonly IConfiguration? _configuration;
    private readonly IHostEnvironment? _environment;
    private readonly HospitalPaymentAllocationService? _allocation;

    public HospitalPaymentOrderService(
        AppDbContext db,
        HospitalCashfreeGatewayService gateway,
        ILogger<HospitalPaymentOrderService> logger,
        IConfiguration? configuration = null,
        IHostEnvironment? environment = null,
        HospitalPaymentAllocationService? allocation = null)
    {
        _db = db;
        _gateway = gateway;
        _logger = logger;
        _configuration = configuration;
        _environment = environment;
        _allocation = allocation;
    }

    public Task<IActionResult> CreateAsync(
        int hospitalId, Billing bill, decimal? amount, string? idempotencyKey)
        => CreateAsync(hospitalId, bill, amount, idempotencyKey, CancellationToken.None);

    public Task<IActionResult> CreateAsync(
        int hospitalId, Billing bill, decimal? amount, string? idempotencyKey, CancellationToken ct)
        => CreateCoreAsync(hospitalId, bill, amount, idempotencyKey,
            false, null, null, ct);

    // A QR uses the same order and invoice reservation, not a second QR ledger.
    // Returns a verified Cashfree paymentSessionId for Cashfree Elements SDK (upiQr)
    // instead of the unsupported S2S Order Pay API.
    public Task<IActionResult> CreateDynamicQrAsync(
        int hospitalId, Billing bill, decimal amount, string idempotencyKey,
        string? desktopBrowser = null, string? desktopOs = null, CancellationToken ct = default)
        => CreateCoreAsync(hospitalId, bill, amount, idempotencyKey,
            true, desktopBrowser, desktopOs, ct);

    // Caller must authenticate the patient and enforce appointment ownership.
    // Reuse the same invoice reservation and gateway order as staff checkout.
    public async Task<IActionResult> CreateForAppointmentAsync(
        int hospitalId, int patientId, int appointmentId,
        string idempotencyKey, CancellationToken ct = default)
    {
        if (hospitalId <= 0 || patientId <= 0 || appointmentId <= 0 ||
            string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
            return new BadRequestObjectResult(new { message = "Valid appointment context and stable idempotency key required." });

        var bills = await _db.Billings.AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.AppointmentId == appointmentId &&
                x.BillingType == "OP")
            .Take(2).ToListAsync(ct);

        Billing bill;
        if (bills.Count == 1)
        {
            bill = bills[0];
            if (bill.PatientId != patientId)
                return new ConflictObjectResult(new { message = "Unique appointment invoice required." });
        }
        else if (bills.Count == 0)
        {
            // Legacy/online bookings without an OP invoice get one atomic OP bill under a serializable lock.
            await using var billCreationTx = await _db.Database.BeginTransactionAsync(
                IsolationLevel.Serializable, ct);

            var lockedAppointment = (await _db.Appointments
                .FromSqlInterpolated($"SELECT * FROM Appointments WHERE Id = {appointmentId} AND HospitalId = {hospitalId} FOR UPDATE")
                .ToListAsync(ct))
                .SingleOrDefault();

            if (lockedAppointment == null ||
                lockedAppointment.PatientId != patientId ||
                lockedAppointment.BranchId is not > 0 ||
                string.Equals(lockedAppointment.PaymentStatus, "Paid", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(lockedAppointment.Status, "Cancelled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(lockedAppointment.Status, "Canceled", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(lockedAppointment.Status, "Completed", StringComparison.OrdinalIgnoreCase))
            {
                return new ConflictObjectResult(new { message = "Appointment is not eligible for a new online payment." });
            }

            var recheckedBills = await _db.Billings.AsNoTracking()
                .Where(x => x.HospitalId == hospitalId && x.AppointmentId == appointmentId &&
                    x.BillingType == "OP")
                .Take(2).ToListAsync(ct);

            if (recheckedBills.Count > 1)
                return new ConflictObjectResult(new { message = "Unique appointment invoice required." });

            if (recheckedBills.Count == 1)
            {
                bill = recheckedBills[0];
                if (bill.PatientId != patientId)
                    return new ConflictObjectResult(new { message = "Unique appointment invoice required." });
                await billCreationTx.CommitAsync(ct);
                _db.Entry(lockedAppointment).State = EntityState.Detached;
            }
            else
            {
                var consultationFee = lockedAppointment.ConsultationFee > 0m
                    ? lockedAppointment.ConsultationFee
                    : await _db.Doctors.AsNoTracking()
                        .Where(d => d.Id == lockedAppointment.DoctorId && d.HospitalId == hospitalId)
                        .Select(d => d.Fees)
                        .FirstOrDefaultAsync(ct);

                if (consultationFee <= 0m || decimal.Round(consultationFee, 2) != consultationFee)
                    return new BadRequestObjectResult(new { message = "Appointment consultation fee must be greater than zero." });

                bill = new Billing
                {
                    AppointmentId = lockedAppointment.Id,
                    PatientId = patientId,
                    DoctorId = lockedAppointment.DoctorId,
                    HospitalId = hospitalId,
                    BranchId = lockedAppointment.BranchId,
                    BillingType = "OP",
                    ConsultationCharge = consultationFee,
                    LabCharge = 0m,
                    MedicineCharge = 0m,
                    SubTotal = consultationFee,
                    Discount = 0m,
                    TaxableAmount = consultationFee,
                    GstPercentage = 0m,
                    GstAmount = 0m,
                    TaxType = "None",
                    TotalAmount = consultationFee,
                    PaymentMode = "Cashfree",
                    Status = "Pending",
                    CreatedAt = DateTime.UtcNow
                };

                _db.Billings.Add(bill);
                await _db.SaveChangesAsync(ct);
                bill.InvoiceNumber = $"BILL-{bill.Id}";
                await _db.SaveChangesAsync(ct);
                await billCreationTx.CommitAsync(ct);
                _db.Entry(lockedAppointment).State = EntityState.Detached;
                _db.Entry(bill).State = EntityState.Detached;
            }
        }
        else
        {
            return new ConflictObjectResult(new { message = "Unique appointment invoice required." });
        }

        return await CreateCoreAsync(hospitalId, bill, null,
            idempotencyKey, false, null, null, ct, appointmentId);
    }

    private async Task<IActionResult> CreateCoreAsync(
        int hospitalId, Billing bill, decimal? amount, string? idempotencyKey,
        bool qr, string? desktopBrowser, string? desktopOs, CancellationToken ct,
        int? appointmentId = null)
    {
        ct.ThrowIfCancellationRequested();
        if (hospitalId <= 0 ||
            bill == null ||
            bill.HospitalId != hospitalId)
        {
            return new ForbidResult();
        }

        if (bill.TotalAmount <= 0)
        {
            return new BadRequestObjectResult(new
            {
                message = "Invoice total must be greater than zero."
            });
        }

        if (decimal.Round(bill.TotalAmount, 2) !=
            bill.TotalAmount)
        {
            return new BadRequestObjectResult(new
            {
                message = "Invoice total has invalid decimal precision."
            });
        }

        idempotencyKey = idempotencyKey?.Trim();

        if (string.IsNullOrWhiteSpace(idempotencyKey))
            idempotencyKey = null;

        // Reserve a private key namespace so checkout cannot reuse a QR order.
        if (idempotencyKey?.StartsWith("qr:", StringComparison.OrdinalIgnoreCase) == true)
            return new BadRequestObjectResult(new { message = "Reserved idempotency key prefix." });

        if (idempotencyKey?.StartsWith("appt:", StringComparison.OrdinalIgnoreCase) == true)
            return new BadRequestObjectResult(new { message = "Reserved idempotency key prefix." });

        if (appointmentId.HasValue)
        {
            if (idempotencyKey == null)
                return new BadRequestObjectResult(new { message = "Stable idempotency key required." });
            var fingerprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes($"{hospitalId}:{bill.PatientId}:{appointmentId}:{idempotencyKey}")));
            idempotencyKey = "appt:" + fingerprint;
        }

        if (qr)
        {
            if (idempotencyKey == null || idempotencyKey.Length > 97)
                return new BadRequestObjectResult(new { message = "QR requires a stable idempotency key (maximum 97 characters)." });
            idempotencyKey = "qr:" + idempotencyKey;
        }

        if (idempotencyKey?.Length > 100)
        {
            return new BadRequestObjectResult(new
            {
                message = "IdempotencyKey cannot exceed 100 characters."
            });
        }

        if (amount.HasValue &&
            (amount.Value <= 0 ||
             decimal.Round(amount.Value, 2) != amount.Value))
        {
            return new BadRequestObjectResult(new
            {
                message = "Payment amount must be positive " +
                          "with at most two decimal places."
            });
        }

        // Check existing order for the same idempotency key.
        if (idempotencyKey != null && !appointmentId.HasValue)
        {
            var previous = await _db.HospitalPaymentOrders
                .AsNoTracking()
                .FirstOrDefaultAsync(x =>
                    x.HospitalId == hospitalId &&
                    x.IdempotencyKey == idempotencyKey, ct);

            if (previous != null)
            {
                return await ReuseExistingOrderAsync(
                    hospitalId,
                    bill,
                    amount,
                    previous, qr, ct);
            }
        }

        var (merchant, merchantError) = await ResolveHospitalMerchantAsync(hospitalId, ct);
        if (merchantError != null)
            return merchantError;

        if (merchant == null ||
            !merchant.IsEnabled || !merchant.IsCredentialVerified || merchant.Provider != "Cashfree")
        {
            return new ConflictObjectResult(new
            {
                message =
                    "Hospital Cashfree merchant is not approved or enabled."
            });
        }

        if (!PaymentModePolicy.IsValidMode(merchant.Mode))
        {
            return new ConflictObjectResult(new
            {
                message = "Invalid hospital Cashfree mode."
            });
        }

        if (!IsFinancialEnvironmentAllowed(merchant.Mode))
            return new ConflictObjectResult(new { message = "Merchant mode does not match the configured financial database environment." });

        var patient = await _db.Patients.AsNoTracking().FirstOrDefaultAsync(x =>
            x.Id == bill.PatientId && x.HospitalId == hospitalId, ct);
        if (patient == null || string.IsNullOrWhiteSpace(patient.Phone))
            return new BadRequestObjectResult(new { message = "Patient phone is required for Cashfree." });
        var phone = patient.Phone.Trim();
        if (phone.StartsWith("+91")) phone = phone[3..].Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(phone, "^[0-9]{10}$"))
            return new BadRequestObjectResult(new { message = "Valid 10-digit patient phone is required." });

        for (var attemptPass = 0; attemptPass < 2; attemptPass++)
        {
            HospitalPaymentOrder order = null!;
            HospitalPaymentOrder? blockingForRecovery = null;
            decimal charge = 0m;
            decimal available = 0m;
            decimal? blockingRequestedAmount = null;
            var reusedExistingOrder = false;

            // Reserve the invoice amount (or identify existing/blocking order) before contacting Cashfree.
            try
            {
                await using (var reservation =
                    await _db.Database.BeginTransactionAsync(
                        IsolationLevel.Serializable, ct))
                {
                    var currentBill = (await _db.Billings
                        .FromSqlInterpolated($"SELECT * FROM Billings WHERE Id = {bill.Id} AND HospitalId = {hospitalId} FOR UPDATE")
                        .AsNoTracking().ToListAsync(ct))
                        .FirstOrDefault();
                    if (currentBill == null || currentBill.PatientId != bill.PatientId ||
                        currentBill.BranchId != bill.BranchId || currentBill.TotalAmount != bill.TotalAmount ||
                        currentBill.Status is "Cancelled" or "Canceled" or "Voided")
                        return new ConflictObjectResult(new { message = "Invoice changed. Reload before payment." });

                    // Recheck the merchant under the reservation transaction for every order type.
                    if (!await _db.HospitalMerchantSettings.AsNoTracking().AnyAsync(x =>
                        x.HospitalId == hospitalId && x.Provider == "Cashfree" &&
                        x.Mode == merchant.Mode && x.IsEnabled && x.IsCredentialVerified &&
                        x.ProviderMerchantAccountId == merchant.ProviderMerchantAccountId, ct))
                        return new ConflictObjectResult(new { message = "Merchant configuration changed. Reload before payment." });

                    // The invoice ledger is shared by payment methods. Do not mix gateway modes.
                    if (await _db.HospitalPaymentOrders.AsNoTracking().AnyAsync(x =>
                            x.HospitalId == hospitalId && x.BillingId == bill.Id && x.Mode != merchant.Mode, ct) ||
                        await _db.HospitalPaymentTransactions.AsNoTracking().AnyAsync(x =>
                            x.HospitalId == hospitalId && x.BillingId == bill.Id && x.Mode != merchant.Mode, ct) ||
                        await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x =>
                            x.HospitalId == hospitalId && x.BillingId == bill.Id && x.Mode != merchant.Mode, ct))
                        return new ConflictObjectResult(new { message = "Invoice contains payment records from another gateway environment. Reconcile before payment." });

                    if (appointmentId.HasValue)
                    {
                        if (currentBill.AppointmentId != appointmentId || currentBill.BillingType != "OP" ||
                            currentBill.BranchId is not > 0 ||
                            !await _db.Appointments.AsNoTracking().AnyAsync(x =>
                                x.Id == appointmentId && x.HospitalId == hospitalId &&
                                x.PatientId == bill.PatientId && x.BranchId == currentBill.BranchId &&
                                x.Status != "Cancelled" && x.Status != "Canceled", ct))
                            return new ConflictObjectResult(new { message = "Appointment invoice context mismatch." });

                        var expectedMerchantAccount = merchant.ProviderMerchantAccountId;
                        if (!await _db.HospitalMerchantSettings.AsNoTracking().AnyAsync(x =>
                                x.HospitalId == hospitalId && x.Provider == "Cashfree" &&
                                x.Mode == merchant.Mode && x.IsEnabled && x.IsCredentialVerified &&
                                (expectedMerchantAccount == null
                                    ? x.ProviderMerchantAccountId == null
                                    : x.ProviderMerchantAccountId == expectedMerchantAccount), ct))
                            return new ConflictObjectResult(new { message = "Appointment merchant context requires verification." });

                        // Legacy attempts have no shared reservation. Never assume they are safe to ignore.
                        if (await _db.PatientAppointmentPayments.AsNoTracking().AnyAsync(x =>
                            x.AppointmentId == appointmentId &&
                            (x.Provider == null || x.Provider != "Cashfree" || x.HospitalLocalOrderId == null), ct))
                            return new ConflictObjectResult(new { message = "Historical appointment payment requires reconciliation." });
                    }

                    // Recheck the idempotency key inside the transaction.
                    if (idempotencyKey != null)
                    {
                        var previous = await _db.HospitalPaymentOrders
                            .AsNoTracking()
                            .FirstOrDefaultAsync(x =>
                                x.HospitalId == hospitalId &&
                                x.IdempotencyKey == idempotencyKey, ct);

                        if (previous != null)
                        {
                            var expectedAttemptAccount = merchant.ProviderMerchantAccountId;
                            if (appointmentId.HasValue &&
                                !await _db.PatientAppointmentPayments.AsNoTracking().AnyAsync(x =>
                                    x.AppointmentId == appointmentId && x.PatientId == bill.PatientId &&
                                    x.HospitalId == hospitalId && x.BillingId == bill.Id &&
                                    x.HospitalLocalOrderId == previous.LocalOrderId &&
                                    x.Provider == "Cashfree" && x.Mode == merchant.Mode &&
                                    x.CashfreeCredentialId == previous.CashfreeCredentialId &&
                                    (expectedAttemptAccount == null
                                        ? x.ProviderMerchantAccountId == null
                                        : x.ProviderMerchantAccountId == expectedAttemptAccount), ct))
                                return new ConflictObjectResult(new { message = "Existing appointment payment requires reconciliation." });

                            await reservation.RollbackAsync(CancellationToken.None);
                            _db.ChangeTracker.Clear();
                            return await ReuseExistingOrderAsync(
                                hospitalId,
                                bill,
                                amount,
                                previous, qr, ct);
                        }
                    }

                    var (credential, credentialError) = await ResolveActiveHospitalCredentialAsync(hospitalId, merchant.Mode, ct);
                    if (credentialError != null)
                        return credentialError;
                    if (credential == null || !credential.HasStoredCredentials() ||
                        !PaymentModePolicy.IsModeAllowed(merchant.Mode, credential.Mode) || !credential.CanUseForNewPayments("Hospital", hospitalId, merchant.Mode))
                        return new ConflictObjectResult(new { message = "Verified Cashfree credentials are required." });

                    if (await _db.CashfreeMerchantCredentials.AsNoTracking().AnyAsync(x =>
                            x.Provider == CashfreeMerchantCredential.ProviderCashfree &&
                            x.MerchantType == CashfreeMerchantCredential.MerchantTypeHospital &&
                            x.HospitalId == hospitalId && x.Mode == merchant.Mode &&
                            x.RetiredAt == null && x.Version > credential.Version, ct))
                        return new ConflictObjectResult(new { message = "A newer Cashfree credential is awaiting verification." });

                    var (balance, balanceError) = await CalculateInvoiceBalanceAsync(hospitalId, bill, ct);
                    if (balanceError != null)
                    {
                        await reservation.RollbackAsync(CancellationToken.None);
                        _db.ChangeTracker.Clear();
                        return balanceError;
                    }

                    available = balance!.Available;
                    var requestedAmount = amount ?? available;

                    if ((available <= 0 || requestedAmount > available) && !appointmentId.HasValue)
                    {
                        var compatibleOrder = await FindCompatiblePendingOrderAsync(
                            hospitalId, bill, merchant.Mode, credential.Id, amount, qr, ct);
                        if (compatibleOrder != null)
                        {
                            if (compatibleOrder.Amount > balance.Outstanding)
                            {
                                await reservation.RollbackAsync(CancellationToken.None);
                                _db.ChangeTracker.Clear();
                                return new ConflictObjectResult(new
                                {
                                    message = "Existing order exceeds current outstanding invoice balance.",
                                    outstandingAmount = balance.Outstanding,
                                    reservedAmount = balance.TotalReserved,
                                    reservedPaymentLinkAmount = balance.LinkReserved
                                });
                            }

                            charge = compatibleOrder.Amount;
                            order = compatibleOrder;
                            reusedExistingOrder = true;
                        }
                        else if (attemptPass == 0)
                        {
                            var blockingOrder = await FindSingleBlockingOrderForReplacementAsync(
                                hospitalId, bill, ct);
                            if (blockingOrder != null)
                            {
                                blockingForRecovery = blockingOrder;
                                blockingRequestedAmount = requestedAmount;
                            }
                        }
                    }

                    if (!reusedExistingOrder && blockingForRecovery == null)
                    {
                        if (available <= 0)
                        {
                            await reservation.RollbackAsync(CancellationToken.None);
                            _db.ChangeTracker.Clear();
                            return new ConflictObjectResult(new
                            {
                                message =
                                    "Invoice has no unreserved outstanding balance.",
                                outstandingAmount = balance.Outstanding,
                                reservedAmount = balance.TotalReserved,
                                reservedPaymentLinkAmount = balance.LinkReserved,
                                canVerify = true,
                                canRetryPayment = false
                            });
                        }

                        charge = amount ?? available;

                        if (charge <= 0 ||
                            charge > available ||
                            decimal.Round(charge, 2) != charge)
                        {
                            await reservation.RollbackAsync(CancellationToken.None);
                            _db.ChangeTracker.Clear();
                            return new BadRequestObjectResult(new
                            {
                                message =
                                    "Payment amount must be positive and " +
                                    "cannot exceed the available balance.",
                                availableAmount = available
                            });
                        }

                        order = new HospitalPaymentOrder
                        {
                            HospitalId = hospitalId,
                            BillingId = bill.Id,
                            PatientId = bill.PatientId,
                            BranchId = bill.BranchId,
                            Amount = charge,
                            Currency = "INR",
                            Mode = merchant.Mode,
                            IdempotencyKey = idempotencyKey,
                            Status = "Creating",
                            CashfreeCredentialId = credential.Id,
                            ExpiresAt = null
                        };

                        order.GatewayOrderId = order.LocalOrderId;
                        _db.HospitalPaymentOrders.Add(order);

                        if (appointmentId.HasValue)
                        {
                            // Both records commit together before the remote order is created.
                            _db.PatientAppointmentPayments.Add(new PatientAppointmentPayment
                            {
                                AppointmentId = appointmentId.Value,
                                HospitalId = hospitalId,
                                PatientId = bill.PatientId,
                                BranchId = bill.BranchId,
                                BillingId = bill.Id,
                                Amount = charge,
                                Currency = "INR",
                                Mode = order.Mode,
                                Provider = "Cashfree",
                                CashfreeCredentialId = credential.Id,
                                ProviderMerchantAccountId = merchant.ProviderMerchantAccountId,
                                LocalOrderId = order.LocalOrderId,
                                HospitalLocalOrderId = order.LocalOrderId,
                                GatewayOrderId = order.GatewayOrderId,
                                GatewayIdempotencyKey = Guid.ParseExact(order.LocalOrderId, "N"),
                                IdempotencyKey = idempotencyKey,
                                RequestFingerprint = idempotencyKey != null && idempotencyKey.Length > 5
                                    ? idempotencyKey[5..]
                                    : order.LocalOrderId,
                                Status = "Creating"
                            });
                        }
                    }

                    if (blockingForRecovery != null)
                    {
                        await reservation.RollbackAsync(CancellationToken.None);
                        _db.ChangeTracker.Clear();
                    }
                    else
                    {
                        await _db.SaveChangesAsync(ct);
                        await reservation.CommitAsync(ct);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _db.ChangeTracker.Clear();
                throw;
            }
            catch (DbUpdateException ex) when (ex.InnerException is MySqlConnector.MySqlException mySqlEx && mySqlEx.Number is 1205 or 1213)
            {
                _db.ChangeTracker.Clear();
                _logger.LogWarning(ex,
                    "Transient database lock conflict reserving Cashfree payment order. HospitalId={HospitalId}, BillingId={BillingId}, AppointmentId={AppointmentId}, MySqlNumber={MySqlNumber}",
                    hospitalId, bill.Id, appointmentId, mySqlEx.Number);
                return new ObjectResult(new
                {
                    message = "Payment reservation is temporarily busy. Please retry creating the payment order."
                })
                {
                    StatusCode = 503
                };
            }
            catch (MySqlConnector.MySqlException ex) when (ex.Number is 1205 or 1213)
            {
                _db.ChangeTracker.Clear();
                _logger.LogWarning(ex,
                    "Transient database lock conflict reserving Cashfree payment order. HospitalId={HospitalId}, BillingId={BillingId}, AppointmentId={AppointmentId}, MySqlNumber={MySqlNumber}",
                    hospitalId, bill.Id, appointmentId, ex.Number);
                return new ObjectResult(new
                {
                    message = "Payment reservation is temporarily busy. Please retry creating the payment order."
                })
                {
                    StatusCode = 503
                };
            }
            catch (DbUpdateException ex) when (ex.InnerException is MySqlConnector.MySqlException mySqlEx && mySqlEx.Number == 1062)
            {
                _db.ChangeTracker.Clear();
                if (idempotencyKey != null && !appointmentId.HasValue)
                {
                    var existing = await _db.HospitalPaymentOrders.AsNoTracking()
                        .FirstOrDefaultAsync(x => x.HospitalId == hospitalId && x.IdempotencyKey == idempotencyKey, ct);
                    if (existing != null)
                    {
                        return await ReuseExistingOrderAsync(hospitalId, bill, amount, existing, qr, ct);
                    }
                }

                _logger.LogWarning(ex,
                    "Duplicate constraint conflict reserving hospital Cashfree order. HospitalId={HospitalId}, BillingId={BillingId}, AppointmentId={AppointmentId}, MySqlNumber={MySqlNumber}",
                    hospitalId, bill.Id, appointmentId, mySqlEx.Number);
                return new ConflictObjectResult(new
                {
                    message = "A concurrent payment request already exists for this invoice. Refresh payment status before retrying."
                });
            }
            catch (Exception ex)
            {
                _db.ChangeTracker.Clear();
                var inner = ex.InnerException;
                var baseEx = ex.GetBaseException();
                MySqlConnector.MySqlException? mySqlEx = null;
                for (var cur = ex; cur != null; cur = cur.InnerException)
                {
                    if (cur is MySqlConnector.MySqlException found)
                    {
                        mySqlEx = found;
                        break;
                    }
                }
                _logger.LogError(ex,
                    "Failed to reserve hospital Cashfree payment order before gateway call. HospitalId={HospitalId}, BillingId={BillingId}, AppointmentId={AppointmentId}, ErrorType={ErrorType}, InnerErrorType={InnerErrorType}, BaseErrorType={BaseErrorType}, MySqlNumber={MySqlNumber}, MySqlSqlState={MySqlSqlState}, BaseErrorMessage={BaseErrorMessage}",
                    hospitalId, bill.Id, appointmentId, ex.GetType().Name, inner?.GetType().Name, baseEx.GetType().Name, mySqlEx?.Number, mySqlEx?.SqlState, baseEx.Message);
                return new ObjectResult(new
                {
                    message = "Unable to reserve hospital payment order. Check server logs before retrying."
                })
                {
                    StatusCode = 500
                };
            }

            if (blockingForRecovery != null)
            {
                var blockingAction = await ResolveBlockingOrderBeforeCreateAsync(
                    hospitalId, bill, blockingForRecovery, blockingRequestedAmount, qr, ct);
                if (blockingAction.ReleasedAndCanCreateFresh)
                    continue;
                return blockingAction.Result!;
            }

            try
            {
                DateTimeOffset remoteExpiry;
                if (!reusedExistingOrder)
                {
                    // LocalOrderId is a persisted GUID in N format; use the same
                    // order ID and mutation key for reconciliation and retries.
                    var created = await _gateway.CreateOrderWithCredentialAsync(
                        hospitalId, order.Mode, charge, order.LocalOrderId,
                        $"patient_{hospitalId}_{order.PatientId}", phone,
                        Guid.ParseExact(order.LocalOrderId, "N"), order.CashfreeCredentialId, ct);

                    if (created.CashfreeCredentialId != order.CashfreeCredentialId ||
                        created.GatewayOrderId != order.GatewayOrderId)
                        throw new InvalidOperationException("Cashfree order identity mismatch.");

                    // Read authoritative expiry before initiating a QR; do not release
                    // reservations solely because an expiry timestamp passes.
                    var remoteOrder = await _gateway.FetchOrderAsync(hospitalId, order.Mode,
                        order.GatewayOrderId!, order.CashfreeCredentialId!.Value, ct);
                    if (!remoteOrder.TryGetProperty("order_expiry_time", out var expiryValue) ||
                        expiryValue.ValueKind != System.Text.Json.JsonValueKind.String ||
                        !DateTimeOffset.TryParse(expiryValue.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal, out remoteExpiry) ||
                        remoteExpiry <= DateTimeOffset.UtcNow)
                        throw new InvalidOperationException("Cashfree order expiry could not be verified.");

                    var nextStatus = "Pending";
                    var changed = await _db.HospitalPaymentOrders
                        .Where(x => x.Id == order.Id && x.HospitalId == hospitalId && x.Status == "Creating")
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.PaymentSessionId, created.PaymentSessionId)
                            .SetProperty(x => x.CfOrderId, created.CfOrderId)
                            .SetProperty(x => x.ExpiresAt, (DateTime?)remoteExpiry.UtcDateTime)
                            .SetProperty(x => x.Status, nextStatus), ct);
                    if (changed != 1)
                        return new ConflictObjectResult(new { message = "Order state changed. Check payment status." });
                    if (appointmentId.HasValue)
                    {
                        var appointmentChanged = await _db.PatientAppointmentPayments
                            .Where(x => x.HospitalLocalOrderId == order.LocalOrderId &&
                                x.HospitalId == hospitalId && x.AppointmentId == appointmentId &&
                                x.Status == "Creating" && !x.GatewayPaymentVerified && !x.AllocationCompleted)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(x => x.CfOrderId, created.CfOrderId)
                                .SetProperty(x => x.ExpiresAt, (DateTime?)remoteExpiry.UtcDateTime)
                                .SetProperty(x => x.UpdatedAtUtc, (DateTime?)DateTime.UtcNow)
                                .SetProperty(x => x.Status, "Pending"), ct);
                        if (appointmentChanged != 1)
                            return new ConflictObjectResult(new { message = "Appointment payment state changed. Check payment status.", order.LocalOrderId });
                    }

                    order.Status = nextStatus;
                    order.PaymentSessionId = created.PaymentSessionId;
                    order.CfOrderId = created.CfOrderId;
                }
                else
                {
                    var inspection = await _gateway.InspectOrderRecoveryAsync(
                        hospitalId, order.Mode, order.GatewayOrderId!, order.Amount,
                        order.CashfreeCredentialId!.Value, ct, expectedCfOrderId: order.CfOrderId);

                    if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminatedOrExpiredUnpaid)
                    {
                        _db.Entry(order).State = EntityState.Detached;
                        var (_, _, conflict) = await MarkOrderCancelledUnderLockAsync(hospitalId, bill, order, ct);
                        if (conflict != null)
                            return conflict;

                        if (attemptPass == 0)
                            continue;

                        var (canRetryAfterRelease, refreshedBalance) =
                            await ComputeCanRetryPaymentAsync(hospitalId, bill, true, ct);
                        return CreateRecoveryConflictResult(
                            order,
                            "Cancelled",
                            inspection.GatewayOrderStatus,
                            inspection.GatewayPaymentStatus,
                            requiresReconciliation: false,
                            canCancelOrder: false,
                            canVerify: false,
                            canResumePayment: false,
                            canRetryPayment: canRetryAfterRelease,
                            reservationReleased: true,
                            paymentConfirmed: false,
                            terminationRequested: false,
                            "Previous Cashfree order expired or was cancelled and its reservation has been released. Retry to generate a fresh payment request.",
                            refreshedBalance);
                    }

                    if (inspection.State != HospitalCashfreeGatewayService.OrderRecoveryState.ActivePayable)
                    {
                        _db.Entry(order).State = EntityState.Detached;
                        return await HandleNonActiveInspectionForCreateAsync(hospitalId, bill, order, inspection, ct);
                    }

                    var remoteOrder = inspection.RawOrder!.Value;
                    if (!remoteOrder.TryGetProperty("order_expiry_time", out var expiryValue) ||
                        expiryValue.ValueKind != System.Text.Json.JsonValueKind.String ||
                        !DateTimeOffset.TryParse(expiryValue.GetString(), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal, out remoteExpiry) ||
                        remoteExpiry <= DateTimeOffset.UtcNow)
                    {
                        // Cashfree says ACTIVE on order_status, yet expiry timestamp already passed.
                        _db.Entry(order).State = EntityState.Detached;
                        return CreateRecoveryConflictResult(
                            order,
                            order.Status,
                            inspection.GatewayOrderStatus,
                            inspection.GatewayPaymentStatus,
                            requiresReconciliation: true,
                            canCancelOrder: IsCancelButtonAllowed(order),
                            canVerify: true,
                            canResumePayment: false,
                            canRetryPayment: false,
                            reservationReleased: false,
                            paymentConfirmed: false,
                            terminationRequested: false,
                            "Cashfree payment session has expired. Refresh payment status or cancel the unpaid request before creating a new one.");
                    }

                    var recoveredSessionId = remoteOrder.TryGetProperty("payment_session_id", out var psEl) &&
                        psEl.ValueKind == System.Text.Json.JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(psEl.GetString())
                        ? psEl.GetString()
                        : order.PaymentSessionId;

                    if (string.IsNullOrWhiteSpace(recoveredSessionId))
                        throw new InvalidOperationException("Cashfree payment session is unavailable for existing order.");

                    if (order.Status != "Pending" || order.PaymentSessionId != recoveredSessionId)
                    {
                        await _db.HospitalPaymentOrders
                            .Where(x => x.Id == order.Id && x.HospitalId == hospitalId &&
                                x.Status != "Captured" && x.Status != "Cancelled" &&
                                x.Status != "TerminationRequested")
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(x => x.PaymentSessionId, recoveredSessionId)
                                .SetProperty(x => x.ExpiresAt, (DateTime?)remoteExpiry.UtcDateTime)
                                .SetProperty(x => x.Status, "Pending"), ct);
                    }

                    order.PaymentSessionId = recoveredSessionId;
                    order.Status = "Pending";
                }
                _db.Entry(order).State = EntityState.Detached;

                if (qr)
                {
                    _logger.LogInformation(
                        "Hospital Cashfree Elements UPI QR session ready. HospitalId={HospitalId}, BillingId={BillingId}, LocalOrderId={LocalOrderId}, Reused={Reused}",
                        hospitalId, bill.Id, order.LocalOrderId, reusedExistingOrder);

                    return new OkObjectResult(new
                    {
                        order.LocalOrderId,
                        gatewayOrderId = order.GatewayOrderId,
                        amount = charge,
                        currency = "INR",
                        paymentSessionId = order.PaymentSessionId,
                        status = "Pending",
                        outstandingAmount = available,
                        mode = order.Mode,
                        isSandbox = order.Mode == PaymentModePolicy.TestMode,
                        integrationType = "ElementsSDK",
                        qrComponent = "upiQr",
                        orderExpiresAtUtc = remoteExpiry.UtcDateTime,
                        reused = reusedExistingOrder,
                        canResumePayment = true,
                        canCancelOrder = true,
                        canVerify = true,
                        canRetryPayment = false,
                        reservationReleased = false,
                        paymentConfirmed = false,
                        requiresReconciliation = false
                    });
                }

                _logger.LogInformation(
                    "Hospital payment order created. " +
                    "HospitalId={HospitalId}, " +
                    "BillingId={BillingId}, " +
                    "LocalOrderId={LocalOrderId}",
                    hospitalId,
                    bill.Id,
                    order.LocalOrderId);

                return new OkObjectResult(new
                {
                    order.LocalOrderId,
                    gatewayOrderId = order.GatewayOrderId,
                    amount = charge,
                    currency = "INR",
                    paymentSessionId = order.PaymentSessionId,
                    status = order.Status,
                    outstandingAmount = available,
                    mode = order.Mode,
                    isSandbox = order.Mode == PaymentModePolicy.TestMode,
                    reused = reusedExistingOrder,
                    canResumePayment = true,
                    canCancelOrder = true,
                    canVerify = true,
                    canRetryPayment = false,
                    reservationReleased = false,
                    paymentConfirmed = false,
                    requiresReconciliation = false
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _db.Entry(order).State = EntityState.Detached;
                throw;
            }
            catch (HospitalCashfreeGatewayService.CashfreeGatewayException cfEx)
            {
                _db.Entry(order).State = EntityState.Detached;
                _logger.LogWarning(
                    cfEx,
                    "Cashfree hospital order error. HospitalId={HospitalId}, BillingId={BillingId}, LocalOrderId={LocalOrderId}, Endpoint={Endpoint}, HttpStatus={HttpStatus}, GatewayCode={GatewayCode}, GatewayType={GatewayType}, GatewayMessage={GatewayMessage}, RequestId={RequestId}",
                    hospitalId, bill.Id, order.LocalOrderId, cfEx.Endpoint, cfEx.HttpStatusCode,
                    cfEx.GatewayCode, cfEx.GatewayType, cfEx.GatewayMessage, cfEx.GatewayRequestId);

                if (cfEx.IsClientRejection)
                {
                    var updatedStatus = order.Status;
                    if (!reusedExistingOrder && order.Status == "Creating" &&
                        string.IsNullOrWhiteSpace(order.PaymentSessionId) &&
                        string.IsNullOrWhiteSpace(order.CfOrderId) &&
                        string.IsNullOrWhiteSpace(order.GatewayPaymentId))
                    {
                        await _db.HospitalPaymentOrders
                            .Where(x => x.Id == order.Id && x.HospitalId == hospitalId &&
                                x.Status == "Creating" && x.GatewayPaymentId == null)
                            .ExecuteUpdateAsync(setters => setters
                                .SetProperty(x => x.Status, "Failed"), ct);
                        updatedStatus = "Failed";
                    }

                    return new ObjectResult(new
                    {
                        code = "CASHFREE_GATEWAY_REJECTED",
                        message = !string.IsNullOrWhiteSpace(cfEx.GatewayMessage)
                            ? $"Cashfree rejected the payment request ({cfEx.GatewayCode ?? $"HTTP {cfEx.HttpStatusCode}"}): {cfEx.GatewayMessage}"
                            : $"Cashfree rejected the payment request (HTTP {cfEx.HttpStatusCode}). Check payment status or cancel before retrying.",
                        order.LocalOrderId,
                        status = updatedStatus,
                        gatewayHttpStatus = cfEx.HttpStatusCode,
                        gatewayErrorCode = cfEx.GatewayCode,
                        gatewayErrorType = cfEx.GatewayType,
                        gatewayMessage = cfEx.GatewayMessage,
                        gatewayRequestId = cfEx.GatewayRequestId,
                        requiresReconciliation = false,
                        canCancelOrder = true,
                        canVerify = true,
                        canResumePayment = false,
                        canRetryPayment = false,
                        reservationReleased = false,
                        paymentConfirmed = false
                    })
                    {
                        StatusCode = 422
                    };
                }

                return new ObjectResult(new
                {
                    message =
                        "Payment order or QR creation could not be confirmed. " +
                        "Check the payment status before retrying.",
                    order.LocalOrderId,
                    status = order.Status,
                    gatewayHttpStatus = cfEx.HttpStatusCode,
                    gatewayErrorCode = cfEx.GatewayCode,
                    gatewayRequestId = cfEx.GatewayRequestId,
                    requiresReconciliation = true,
                    canCancelOrder = IsCancelButtonAllowed(order),
                    canVerify = true,
                    canResumePayment = false,
                    canRetryPayment = false,
                    reservationReleased = false,
                    paymentConfirmed = false
                })
                {
                    StatusCode = 502
                };
            }
            catch (Exception ex)
            {
                // The remote Cashfree order might have been created
                // even if the local response or database update failed.
                // Do not automatically create another order.
                _logger.LogError(
                    ex,
                    "Hospital Cashfree order creation outcome uncertain. " +
                    "HospitalId={HospitalId}, " +
                    "BillingId={BillingId}, " +
                    "LocalOrderId={LocalOrderId}",
                    hospitalId,
                    bill.Id,
                    order.LocalOrderId);

                // Keep the reservation until remote status is confirmed. A timeout
                // is not proof of failure. Recovery must resolve Creating orders.
                _db.Entry(order).State = EntityState.Detached;

                return new ObjectResult(new
                {
                    message =
                        "Payment order or QR creation could not be confirmed. " +
                        "Check the payment status before retrying.",
                    order.LocalOrderId,
                    status = order.Status,
                    requiresReconciliation = true,
                    canCancelOrder = IsCancelButtonAllowed(order),
                    canVerify = true,
                    canResumePayment = false,
                    canRetryPayment = false,
                    reservationReleased = false,
                    paymentConfirmed = false
                })
                {
                    StatusCode = 502
                };
            }
        }

        return new ConflictObjectResult(new
        {
            message = "Unable to reserve a fresh payment order. Refresh payment status before retrying."
        });
    }

    private sealed record BlockingOrderResolution(bool ReleasedAndCanCreateFresh, IActionResult? Result = null);

    private async Task<BlockingOrderResolution> ResolveBlockingOrderBeforeCreateAsync(
        int hospitalId,
        Billing bill,
        HospitalPaymentOrder blockingOrder,
        decimal? requestedAmount,
        bool qr,
        CancellationToken ct)
    {
        if (blockingOrder.CashfreeCredentialId is null or <= 0 ||
            string.IsNullOrWhiteSpace(blockingOrder.GatewayOrderId))
        {
            return new BlockingOrderResolution(false, CreateRecoveryConflictResult(
                blockingOrder,
                blockingOrder.Status,
                null,
                null,
                requiresReconciliation: true,
                canCancelOrder: IsCancelButtonAllowed(blockingOrder),
                canVerify: true,
                canResumePayment: false,
                canRetryPayment: false,
                reservationReleased: false,
                paymentConfirmed: false,
                terminationRequested: blockingOrder.Status == "TerminationRequested",
                "Existing payment request requires reconciliation before creating a new payment."));
        }

        try
        {
            var allowNotFound = AllowNotFoundOrder(blockingOrder);
            var inspection = await _gateway.InspectOrderRecoveryAsync(
                hospitalId, blockingOrder.Mode, blockingOrder.GatewayOrderId, blockingOrder.Amount,
                blockingOrder.CashfreeCredentialId.Value, ct, allowNotFound, blockingOrder.CfOrderId);

            if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminatedOrExpiredUnpaid)
            {
                var (_, _, conflict) = await MarkOrderCancelledUnderLockAsync(hospitalId, bill, blockingOrder, ct);
                if (conflict != null)
                    return new BlockingOrderResolution(false, conflict);
                return new BlockingOrderResolution(true);
            }

            return new BlockingOrderResolution(false,
                await HandleNonActiveInspectionForCreateAsync(hospitalId, bill, blockingOrder, inspection, ct, requestedAmount));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex,
                "Failed inspecting blocking order before create. HospitalId={HospitalId}, OrderId={OrderId}",
                hospitalId, blockingOrder.Id);
            return new BlockingOrderResolution(false, CreateRecoveryConflictResult(
                blockingOrder,
                blockingOrder.Status,
                null,
                null,
                requiresReconciliation: true,
                canCancelOrder: IsCancelButtonAllowed(blockingOrder),
                canVerify: true,
                canResumePayment: false,
                canRetryPayment: false,
                reservationReleased: false,
                paymentConfirmed: false,
                terminationRequested: blockingOrder.Status == "TerminationRequested",
                "Could not verify existing Cashfree payment status. Check payment status before retrying."));
        }
    }

    private async Task<IActionResult> HandleNonActiveInspectionForCreateAsync(
        int hospitalId,
        Billing bill,
        HospitalPaymentOrder order,
        HospitalCashfreeGatewayService.OrderRecoveryInspection inspection,
        CancellationToken ct,
        decimal? requestedAmount = null)
    {
        if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.Paid)
        {
            if (_allocation != null)
            {
                var allocResult = await _allocation.VerifyAndAllocateOrderAsync(
                    order, inspection.SuccessfulPaymentId, ct);
                _db.ChangeTracker.Clear();
                if (allocResult.StatusCode == 200)
                {
                    return CreateRecoveryConflictResult(
                        order,
                        "Captured",
                        inspection.GatewayOrderStatus,
                        inspection.GatewayPaymentStatus ?? "SUCCESS",
                        requiresReconciliation: false,
                        canCancelOrder: false,
                        canVerify: false,
                        canResumePayment: false,
                        canRetryPayment: false,
                        reservationReleased: false,
                        paymentConfirmed: true,
                        terminationRequested: false,
                        "Cashfree already completed payment for this order and it has now been applied to the invoice.");
                }
            }

            return CreateRecoveryConflictResult(
                order,
                order.Status,
                inspection.GatewayOrderStatus,
                inspection.GatewayPaymentStatus,
                requiresReconciliation: true,
                canCancelOrder: false,
                canVerify: true,
                canResumePayment: false,
                canRetryPayment: false,
                reservationReleased: false,
                paymentConfirmed: false,
                terminationRequested: false,
                inspection.ConflictMessage ?? "Cashfree recorded a completed payment for this order. Refresh payment status to confirm it.");
        }

        if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminationPending)
        {
            await MarkOrderTerminationRequestedUnderLockAsync(hospitalId, bill, order, ct);
            return CreateRecoveryConflictResult(
                order,
                "TerminationRequested",
                inspection.GatewayOrderStatus,
                inspection.GatewayPaymentStatus,
                requiresReconciliation: true,
                canCancelOrder: false,
                canVerify: true,
                canResumePayment: false,
                canRetryPayment: false,
                reservationReleased: false,
                paymentConfirmed: false,
                terminationRequested: true,
                "Waiting for Cashfree cancellation confirmation before starting a new payment.");
        }

        if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.ActivePayable)
        {
            var isExpiredLocally = order.ExpiresAt.HasValue && order.ExpiresAt.Value <= DateTime.UtcNow;
            var canResume = !string.IsNullOrWhiteSpace(order.PaymentSessionId) && !isExpiredLocally && IsFinancialEnvironmentAllowed(order.Mode);
            var message = requestedAmount.HasValue && requestedAmount.Value != order.Amount
                ? $"An active Cashfree payment request for INR {order.Amount:0.00} is reserving the invoice balance. Resume or cancel it before creating a request for INR {requestedAmount.Value:0.00}."
                : "An existing active Cashfree payment session is available. Resume payment or cancel the unpaid request before creating a new order.";
            return CreateRecoveryConflictResult(
                order,
                order.Status,
                inspection.GatewayOrderStatus,
                inspection.GatewayPaymentStatus,
                requiresReconciliation: false,
                canCancelOrder: IsCancelButtonAllowed(order),
                canVerify: true,
                canResumePayment: canResume,
                canRetryPayment: false,
                reservationReleased: false,
                paymentConfirmed: false,
                terminationRequested: false,
                message);
        }

        return CreateRecoveryConflictResult(
            order,
            order.Status,
            inspection.GatewayOrderStatus,
            inspection.GatewayPaymentStatus,
            requiresReconciliation: true,
            canCancelOrder: false,
            canVerify: true,
            canResumePayment: false,
            canRetryPayment: false,
            reservationReleased: false,
            paymentConfirmed: false,
            terminationRequested: false,
            inspection.ConflictMessage ?? $"Existing Cashfree order status is {inspection.GatewayOrderStatus}. Check payment status before retrying.");
    }

    private async Task<HospitalPaymentOrder?> FindSingleBlockingOrderForReplacementAsync(
        int hospitalId, Billing bill, CancellationToken ct)
    {
        var openOrders = await _db.HospitalPaymentOrders
            .AsNoTracking()
            .Where(x =>
                x.HospitalId == hospitalId &&
                x.BillingId == bill.Id &&
                x.Status != "Captured" &&
                x.Status != "Cancelled")
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .Take(2)
            .ToListAsync(ct);

        if (openOrders.Count != 1)
            return null;

        var candidate = openOrders[0];
        if (candidate.PatientId != bill.PatientId ||
            candidate.BranchId != bill.BranchId ||
            candidate.Currency != "INR" ||
            candidate.CashfreeCredentialId is null or <= 0 ||
            string.IsNullOrWhiteSpace(candidate.GatewayOrderId))
            return null;

        if (await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == candidate.Id, ct) ||
            await _db.HospitalPaymentTransactions.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == candidate.Id, ct) ||
            await _db.PatientAppointmentPayments.AsNoTracking().AnyAsync(x => x.HospitalLocalOrderId == candidate.LocalOrderId, ct))
            return null;

        return candidate;
    }

    private static bool AllowNotFoundOrder(HospitalPaymentOrder order) =>
        order.Status == "Creating" ||
        (order.Status == "Failed" &&
         string.IsNullOrWhiteSpace(order.PaymentSessionId) &&
         string.IsNullOrWhiteSpace(order.CfOrderId) &&
         string.IsNullOrWhiteSpace(order.GatewayPaymentId));

    /// <summary>
    /// Safely reuses an existing Cashfree order on idempotent retries only after
    /// verifying order and payment attempts directly with Cashfree.
    /// </summary>
    private async Task<IActionResult> ReuseExistingOrderAsync(
        int hospitalId,
        Billing bill,
        decimal? amount,
        HospitalPaymentOrder previous,
        bool qr,
        CancellationToken ct)
    {
        if (previous.HospitalId != hospitalId || previous.BillingId != bill.Id ||
            previous.PatientId != bill.PatientId || previous.BranchId != bill.BranchId ||
            (amount.HasValue &&
             previous.Amount != amount.Value))
        {
            return new ConflictObjectResult(new
            {
                message =
                    "This idempotency key belongs to a " +
                    "different invoice or amount."
            });
        }

        if (!IsFinancialEnvironmentAllowed(previous.Mode))
            return new ConflictObjectResult(new { message = "Existing order belongs to a different financial environment.", previous.LocalOrderId });

        if (previous.Status == "Captured")
        {
            var allocated = _allocation != null && await _allocation.HasExactOrderAllocationAsync(previous, ct);
            return CreateRecoveryConflictResult(
                previous,
                previous.Status,
                allocated ? "PAID" : null,
                allocated ? "SUCCESS" : null,
                requiresReconciliation: !allocated,
                canCancelOrder: false,
                canVerify: !allocated,
                canResumePayment: false,
                canRetryPayment: false,
                reservationReleased: false,
                paymentConfirmed: allocated,
                terminationRequested: false,
                allocated
                    ? "Payment for this request is already completed and applied."
                    : "Payment capture requires ledger verification.");
        }

        if (previous.Status == "Cancelled")
        {
            return CreateRecoveryConflictResult(
                previous,
                "Cancelled",
                "TERMINATED",
                null,
                requiresReconciliation: false,
                canCancelOrder: false,
                canVerify: false,
                canResumePayment: false,
                canRetryPayment: true,
                reservationReleased: true,
                paymentConfirmed: false,
                terminationRequested: false,
                "Previous payment request was cancelled and its balance released. Start a new payment request.");
        }

        if (string.IsNullOrWhiteSpace(previous.GatewayOrderId) || previous.CashfreeCredentialId is null or <= 0)
        {
            return CreateRecoveryConflictResult(
                previous,
                previous.Status,
                null,
                null,
                requiresReconciliation: true,
                canCancelOrder: false,
                canVerify: true,
                canResumePayment: false,
                canRetryPayment: false,
                reservationReleased: false,
                paymentConfirmed: false,
                terminationRequested: false,
                "Cashfree session is unavailable. Reconcile the order.");
        }

        try
        {
            var inspection = await _gateway.InspectOrderRecoveryAsync(
                hospitalId, previous.Mode, previous.GatewayOrderId, previous.Amount,
                previous.CashfreeCredentialId.Value, ct, AllowNotFoundOrder(previous), previous.CfOrderId);

            if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminatedOrExpiredUnpaid)
            {
                var (_, _, conflict) = await MarkOrderCancelledUnderLockAsync(hospitalId, bill, previous, ct);
                if (conflict != null)
                    return conflict;

                var (canRetryAfterRelease, refreshedBalance) =
                    await ComputeCanRetryPaymentAsync(hospitalId, bill, true, ct);
                return CreateRecoveryConflictResult(
                    previous,
                    "Cancelled",
                    inspection.GatewayOrderStatus,
                    inspection.GatewayPaymentStatus,
                    requiresReconciliation: false,
                    canCancelOrder: false,
                    canVerify: false,
                    canResumePayment: false,
                    canRetryPayment: canRetryAfterRelease,
                    reservationReleased: true,
                    paymentConfirmed: false,
                    terminationRequested: false,
                    "Previous payment session expired or was terminated on Cashfree and its balance has been released. Start a fresh payment attempt.",
                    refreshedBalance);
            }

            if (inspection.State != HospitalCashfreeGatewayService.OrderRecoveryState.ActivePayable)
                return await HandleNonActiveInspectionForCreateAsync(hospitalId, bill, previous, inspection, ct);

            var remoteOrder = inspection.RawOrder!.Value;
            if (!remoteOrder.TryGetProperty("order_expiry_time", out var expiryEl) ||
                expiryEl.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(expiryEl.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var remoteExpiry) ||
                remoteExpiry <= DateTimeOffset.UtcNow)
            {
                return CreateRecoveryConflictResult(
                    previous,
                    previous.Status,
                    inspection.GatewayOrderStatus,
                    inspection.GatewayPaymentStatus,
                    requiresReconciliation: true,
                    canCancelOrder: IsCancelButtonAllowed(previous),
                    canVerify: true,
                    canResumePayment: false,
                    canRetryPayment: false,
                    reservationReleased: false,
                    paymentConfirmed: false,
                    terminationRequested: false,
                    "This payment attempt is no longer active. Check status or cancel the unpaid request before starting another attempt.");
            }

            var remoteSessionId = remoteOrder.TryGetProperty("payment_session_id", out var psEl) &&
                                  psEl.ValueKind == JsonValueKind.String &&
                                  !string.IsNullOrWhiteSpace(psEl.GetString())
                ? psEl.GetString()
                : previous.PaymentSessionId;
            var remoteCfOrderId = remoteOrder.TryGetProperty("cf_order_id", out var cfEl) &&
                                  cfEl.ValueKind == JsonValueKind.String &&
                                  !string.IsNullOrWhiteSpace(cfEl.GetString())
                ? cfEl.GetString()
                : previous.CfOrderId;

            if (string.IsNullOrWhiteSpace(remoteSessionId))
            {
                return CreateRecoveryConflictResult(
                    previous,
                    previous.Status,
                    inspection.GatewayOrderStatus,
                    inspection.GatewayPaymentStatus,
                    requiresReconciliation: true,
                    canCancelOrder: IsCancelButtonAllowed(previous),
                    canVerify: true,
                    canResumePayment: false,
                    canRetryPayment: false,
                    reservationReleased: false,
                    paymentConfirmed: false,
                    terminationRequested: false,
                    "Cashfree session is unavailable. Reconcile the order.");
            }

            if (previous.Status != "Pending" ||
                previous.PaymentSessionId != remoteSessionId ||
                previous.CfOrderId != remoteCfOrderId)
            {
                await _db.HospitalPaymentOrders
                    .Where(x => x.Id == previous.Id && x.HospitalId == hospitalId &&
                        x.Status != "Captured" && x.Status != "Cancelled" && x.Status != "TerminationRequested")
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.PaymentSessionId, remoteSessionId)
                        .SetProperty(x => x.CfOrderId, remoteCfOrderId)
                        .SetProperty(x => x.ExpiresAt, (DateTime?)remoteExpiry.UtcDateTime)
                        .SetProperty(x => x.Status, "Pending"), ct);
            }

            return new OkObjectResult(new
            {
                previous.LocalOrderId,
                gatewayOrderId = previous.GatewayOrderId,
                amount = previous.Amount,
                currency = previous.Currency,
                paymentSessionId = remoteSessionId,
                status = "Pending",
                mode = previous.Mode,
                isSandbox = previous.Mode == PaymentModePolicy.TestMode,
                integrationType = qr ? "ElementsSDK" : "CashfreeCheckout",
                qrComponent = qr ? "upiQr" : null,
                orderExpiresAtUtc = remoteExpiry.UtcDateTime,
                reused = true,
                canResumePayment = true,
                canCancelOrder = true,
                canVerify = true,
                canRetryPayment = false,
                reservationReleased = false,
                paymentConfirmed = false,
                requiresReconciliation = false
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex,
                "Failed verifying existing order with Cashfree on idempotent replay. HospitalId={HospitalId}, OrderId={OrderId}",
                hospitalId, previous.Id);
            return new ObjectResult(new
            {
                message = "Could not verify the existing payment order with Cashfree. Check payment status before retrying.",
                previous.LocalOrderId,
                status = previous.Status,
                requiresReconciliation = true,
                canCancelOrder = IsCancelButtonAllowed(previous),
                canVerify = true,
                canResumePayment = false,
                canRetryPayment = false,
                reservationReleased = false,
                paymentConfirmed = false
            })
            {
                StatusCode = 502
            };
        }
    }

    /// <summary>
    /// Finds a single active unpaid order on the invoice that matches the current
    /// merchant, credential, currency, and requested amount so it can be safely
    /// reused without creating a duplicate reservation. When initiating a QR, unpaid
    /// Pending, QrInitiating, QrIssued, Expired, and Failed orders are eligible
    /// because CreateDynamicQrAsync verifies Cashfree status and payments before issuing a QR.
    /// Caller must hold the invoice Serializable transaction lock.
    /// </summary>
    private async Task<HospitalPaymentOrder?> FindCompatiblePendingOrderAsync(
        int hospitalId,
        Billing bill,
        string mode,
        int credentialId,
        decimal? requestedAmount,
        bool qr,
        CancellationToken ct)
    {
        var minExpiry = DateTime.UtcNow.AddMinutes(1);
        var candidates = qr
            ? await _db.HospitalPaymentOrders
                .FromSqlInterpolated($"SELECT * FROM HospitalPaymentOrders WHERE HospitalId = {hospitalId} AND BillingId = {bill.Id} AND Status IN ('Pending', 'QrInitiating', 'QrIssued', 'Expired', 'Failed') FOR UPDATE")
                .ToListAsync(ct)
            : await _db.HospitalPaymentOrders
                .FromSqlInterpolated($"SELECT * FROM HospitalPaymentOrders WHERE HospitalId = {hospitalId} AND BillingId = {bill.Id} AND Status = 'Pending' FOR UPDATE")
                .AsNoTracking()
                .ToListAsync(ct);

        HospitalPaymentOrder? match = null;
        foreach (var candidate in candidates)
        {
            if (candidate.PatientId != bill.PatientId ||
                candidate.BranchId != bill.BranchId ||
                candidate.Currency != "INR" ||
                candidate.Mode != mode ||
                candidate.CashfreeCredentialId != credentialId ||
                string.IsNullOrWhiteSpace(candidate.GatewayOrderId) ||
                string.IsNullOrWhiteSpace(candidate.PaymentSessionId) ||
                (!qr && !string.IsNullOrWhiteSpace(candidate.GatewayPaymentId)) ||
                (candidate.ExpiresAt.HasValue && candidate.ExpiresAt.Value <= minExpiry) ||
                (candidate.IdempotencyKey != null &&
                 ((!qr && candidate.IdempotencyKey.StartsWith("qr:", StringComparison.OrdinalIgnoreCase)) ||
                  candidate.IdempotencyKey.StartsWith("appt:", StringComparison.OrdinalIgnoreCase))))
                continue;

            if (requestedAmount.HasValue && candidate.Amount != requestedAmount.Value)
                continue;

            if (await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == candidate.Id, ct) ||
                await _db.HospitalPaymentTransactions.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == candidate.Id, ct) ||
                await _db.PatientAppointmentPayments.AsNoTracking().AnyAsync(x => x.HospitalLocalOrderId == candidate.LocalOrderId, ct))
                continue;

            if (match != null)
            {
                if (qr)
                {
                    foreach (var row in candidates)
                        _db.Entry(row).State = EntityState.Detached;
                }
                return null; // Ambiguous multiple pending orders; require explicit review/cancellation.
            }

            match = candidate;
        }

        if (qr)
        {
            foreach (var row in candidates)
            {
                if (!ReferenceEquals(row, match))
                    _db.Entry(row).State = EntityState.Detached;
            }
        }

        return match;
    }

    private async Task<(HospitalMerchantSetting? Merchant, IActionResult? Error)> ResolveHospitalMerchantAsync(
        int hospitalId,
        CancellationToken ct)
    {
        var merchants = await _db.HospitalMerchantSettings
            .AsNoTracking()
            .Where(x => x.HospitalId == hospitalId)
            .OrderByDescending(x => x.Id)
            .Take(2)
            .ToListAsync(ct);

        if (merchants.Count > 1)
        {
            _logger.LogError(
                "Multiple HospitalMerchantSettings rows found for HospitalId={HospitalId}. Reconcile merchant configuration.",
                hospitalId);
            return (null, new ConflictObjectResult(new
            {
                message = "Multiple Cashfree merchant settings exist for this hospital. Reconcile merchant settings before creating a payment order."
            }));
        }

        return (merchants.Count == 1 ? merchants[0] : null, null);
    }

    private async Task<(CashfreeMerchantCredential? Credential, IActionResult? Error)> ResolveActiveHospitalCredentialAsync(
        int hospitalId,
        string mode,
        CancellationToken ct)
    {
        var credentials = await _db.CashfreeMerchantCredentials
            .AsNoTracking()
            .Where(x =>
                x.Provider == CashfreeMerchantCredential.ProviderCashfree &&
                x.MerchantType == CashfreeMerchantCredential.MerchantTypeHospital &&
                x.HospitalId == hospitalId &&
                x.Mode == mode &&
                x.IsActive &&
                x.IsVerified &&
                x.RetiredAt == null)
            .OrderByDescending(x => x.Version)
            .ThenByDescending(x => x.Id)
            .Take(2)
            .ToListAsync(ct);

        if (credentials.Count > 1)
        {
            _logger.LogError(
                "Multiple active verified CashfreeMerchantCredentials found for HospitalId={HospitalId}, Mode={Mode}. Reconcile credentials before creating a payment order.",
                hospitalId, mode);
            return (null, new ConflictObjectResult(new
            {
                message = "Multiple active Cashfree credentials exist for this hospital. Reconcile Payment Settings before creating a payment order."
            }));
        }

        return (credentials.Count == 1 ? credentials[0] : null, null);
    }

    private bool IsFinancialEnvironmentAllowed(string? mode) =>
        PaymentModePolicy.IsFinancialEnvironmentAllowed(_configuration, _db, mode, _environment);

    private sealed record InvoiceBalanceSummary(
        decimal AlreadyPaid,
        decimal Outstanding,
        decimal OrderReserved,
        decimal LegacyQrReserved,
        decimal LinkReserved,
        decimal TotalReserved,
        decimal Available);

    private async Task<(InvoiceBalanceSummary? Balance, IActionResult? Error)> CalculateInvoiceBalanceAsync(
        int hospitalId, Billing bill, CancellationToken ct)
    {
        var paid = await _db.BillingPaymentTransactions
            .AsNoTracking()
            .Where(x =>
                x.HospitalId == hospitalId &&
                x.BillingId == bill.Id &&
                x.Status == "Paid")
            .SumAsync(x => (decimal?)x.Amount, ct) ?? 0m;

        var refunded = await _db.HospitalPaymentRefunds
            .AsNoTracking()
            .Where(x =>
                x.HospitalId == hospitalId &&
                x.BillingId == bill.Id &&
                (x.Status == "processed" || x.Status == "SUCCESS"))
            .SumAsync(x => (decimal?)x.Amount, ct) ?? 0m;

        var lostDisputes = await _db.HospitalPaymentDisputes.AsNoTracking()
            .Where(x => x.HospitalId == hospitalId &&
                x.Transaction.BillingId == bill.Id && x.Status == "Lost")
            .SumAsync(x => (decimal?)x.Amount, ct) ?? 0m;

        if (paid < 0m || refunded < 0m || lostDisputes < 0m ||
            refunded + lostDisputes > paid)
            return (null, new ConflictObjectResult(new { message = "Invoice ledger requires reconciliation." }));

        var alreadyPaid = paid - refunded - lostDisputes;

        var orderReserved = await _db.HospitalPaymentOrders
            .AsNoTracking()
            .Where(x =>
                x.HospitalId == hospitalId &&
                x.BillingId == bill.Id &&
                x.Status != "Captured" && x.Status != "Cancelled")
            .SumAsync(x => (decimal?)x.Amount, ct) ?? 0m;

        // Legacy standalone QR records can still represent outstanding funds.
        // New order-backed QR attempts never insert a second reservation here.
        var legacyQrReserved = await _db.HospitalPaymentQrs.AsNoTracking()
            .Where(x => x.HospitalId == hospitalId && x.BillingId == bill.Id &&
                (x.Status == "Active" || x.Status == "Creating" || x.Status == "ReviewRequired"))
            .SumAsync(x => (decimal?)x.Amount, ct) ?? 0m;

        // Hosted payment links reserve invoice funds independently of orders.
        // Share the exact same reservation filter across orders, links, and cash billing.
        var linkRows = HospitalPaymentLink.ActiveCashfreeReservations(_db.HospitalPaymentLinks, hospitalId, bill.Id);

        if (await linkRows.AnyAsync(x => x.Amount == null || x.Amount <= 0m ||
                x.Currency != "INR", ct))
            return (null, new ConflictObjectResult(new { message = "Payment link reservation requires reconciliation." }));

        var paymentLinkReserved = await linkRows.SumAsync(x => x.Amount, ct) ?? 0m;

        // A paid link is excluded only after its allocation has been recorded.
        if (await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x =>
            x.HospitalId == hospitalId && x.BillingId == bill.Id &&
            x.Provider == "Cashfree" && x.Status == "Paid" &&
            (x.Amount == null || x.Amount <= 0m || x.PaidAmount != x.Amount ||
             x.PaidAtUtc == null || x.HospitalPaymentOrderId == null ||
             x.HospitalPaymentTransactionId == null || x.GatewayPaymentId == null ||
             !_db.HospitalPaymentTransactions.Any(t =>
                t.Id == x.HospitalPaymentTransactionId && t.HospitalId == hospitalId &&
                t.BillingId == bill.Id && t.HospitalPaymentOrderId == x.HospitalPaymentOrderId &&
                t.GatewayPaymentId == x.GatewayPaymentId && t.Status == "Captured" &&
                t.Amount == x.Amount && _db.BillingPaymentTransactions.Any(l =>
                    l.Id == t.BillingPaymentTransactionId && l.HospitalId == hospitalId &&
                    l.BillingId == bill.Id && l.PaymentMethod == "Cashfree" &&
                    l.ReferenceNumber == t.GatewayPaymentId && l.Status == "Paid" &&
                    l.Amount == t.Amount))), ct))
            return (null, new ConflictObjectResult(new { message = "Paid payment link requires ledger reconciliation." }));

        if (orderReserved < 0m || legacyQrReserved < 0m || paymentLinkReserved < 0m)
            return (null, new ConflictObjectResult(new { message = "Invalid payment reservations require reconciliation." }));

        // Until link-to-order conversion is implemented atomically, count both
        // unresolved reservations conservatively rather than risk overpayment.
        var totalReserved = orderReserved + legacyQrReserved + paymentLinkReserved;
        var outstanding = Math.Max(0m, bill.TotalAmount - alreadyPaid);
        var available = Math.Round(
            bill.TotalAmount - alreadyPaid - totalReserved,
            2,
            MidpointRounding.AwayFromZero);

        return (new InvoiceBalanceSummary(
            alreadyPaid,
            outstanding,
            orderReserved,
            legacyQrReserved,
            paymentLinkReserved,
            totalReserved,
            available), null);
    }

    public sealed record InvoiceAvailabilitySnapshot(
        decimal AlreadyPaid,
        decimal OutstandingAmount,
        decimal ReservedAmount,
        decimal AvailableAmount,
        bool CanRetryPayment);

    public sealed record BackgroundCancellationRecoveryResult(
        string Outcome,
        string LocalStatus,
        string? GatewayOrderStatus,
        string? GatewayPaymentStatus,
        string? SuccessfulPaymentId,
        bool ReservationReleased,
        string Message);

    public async Task<(InvoiceAvailabilitySnapshot? Snapshot, IActionResult? Error)> GetInvoiceAvailabilityAsync(
        int hospitalId,
        Billing bill,
        CancellationToken ct = default)
    {
        if (hospitalId <= 0 || bill == null || bill.HospitalId != hospitalId)
            return (null, new ForbidResult());

        var (balance, balanceError) = await CalculateInvoiceBalanceAsync(hospitalId, bill, ct);
        if (balanceError != null || balance == null)
            return (null, balanceError);

        var available = Math.Max(0m, balance.Available);
        return (new InvoiceAvailabilitySnapshot(
            balance.AlreadyPaid,
            balance.Outstanding,
            balance.TotalReserved,
            available,
            available > 0m), null);
    }

    private async Task<(bool CanRetryPayment, InvoiceBalanceSummary? Balance)> ComputeCanRetryPaymentAsync(
        int hospitalId,
        Billing bill,
        bool cancelled,
        CancellationToken ct)
    {
        if (!cancelled)
            return (false, null);

        var (balance, balanceError) = await CalculateInvoiceBalanceAsync(hospitalId, bill, ct);
        if (balanceError != null || balance == null)
            return (false, null);

        return (balance.Available > 0m, balance);
    }

    /// <summary>
    /// Returns non-secret Cashfree gateway availability and dynamic payment mode metadata
    /// for the hospital's billing staff.
    /// </summary>
    public async Task<IActionResult> GetGatewayStatusAsync(
        int hospitalId, CancellationToken ct = default)
    {
        if (hospitalId <= 0)
            return new ForbidResult();

        var (merchant, merchantError) = await ResolveHospitalMerchantAsync(hospitalId, ct);

        bool merchantReady = merchantError == null &&
            merchant != null &&
            merchant.IsEnabled &&
            merchant.IsCredentialVerified &&
            merchant.Provider == "Cashfree" &&
            PaymentModePolicy.IsValidMode(merchant.Mode) &&
            IsFinancialEnvironmentAllowed(merchant.Mode);

        bool credentialReady = false;
        if (merchantReady && merchant != null)
        {
            var (credential, credentialError) = await ResolveActiveHospitalCredentialAsync(hospitalId, merchant.Mode, ct);

            credentialReady = credentialError == null &&
                credential != null &&
                credential.HasStoredCredentials() &&
                PaymentModePolicy.IsModeAllowed(merchant.Mode, credential.Mode) &&
                credential.CanUseForNewPayments("Hospital", hospitalId, merchant.Mode);
        }

        bool enabled = merchantReady && credentialReady;
        bool paymentLinksEnabled = enabled &&
            (_configuration?.GetValue<bool>("Payments:HospitalPaymentLinks:Enabled") ?? false);

        var supportedMethods = enabled
            ? (paymentLinksEnabled
                ? new[] { "qr", "card", "netbanking", "payment_link" }
                : new[] { "qr", "card", "netbanking" })
            : Array.Empty<string>();

        return new OkObjectResult(new
        {
            enabled,
            provider = "Cashfree",
            mode = merchant?.Mode,
            isSandbox = string.Equals(merchant?.Mode, PaymentModePolicy.TestMode, StringComparison.OrdinalIgnoreCase),
            paymentLinksEnabled,
            supportedMethods,
            appliesToBillingTypes = new[] { "OP", "Lab", "Pharmacy" }
        });
    }

    /// <summary>
    /// Lists active non-terminal orders and current reservation balances for a billing invoice.
    /// </summary>
    public async Task<IActionResult> GetBillingOrdersAsync(
        int hospitalId, Billing bill, CancellationToken ct = default)
    {
        if (hospitalId <= 0 || bill == null || bill.HospitalId != hospitalId)
            return new ForbidResult();

        var (balance, balanceError) = await CalculateInvoiceBalanceAsync(hospitalId, bill, ct);
        if (balanceError != null)
            return balanceError;

        var activeOrders = await _db.HospitalPaymentOrders
            .AsNoTracking()
            .Where(x =>
                x.HospitalId == hospitalId &&
                x.BillingId == bill.Id &&
                x.Status != "Captured" && x.Status != "Cancelled")
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync(ct);

        var orderIds = activeOrders.Select(x => x.Id).ToList();
        var linkedOrderIds = orderIds.Count == 0
            ? new System.Collections.Generic.HashSet<long>()
            : (await _db.HospitalPaymentLinks.AsNoTracking()
                .Where(x => x.HospitalId == hospitalId &&
                    x.HospitalPaymentOrderId.HasValue &&
                    orderIds.Contains(x.HospitalPaymentOrderId.Value))
                .Select(x => x.HospitalPaymentOrderId!.Value)
                .ToListAsync(ct)).ToHashSet();

        var now = DateTime.UtcNow;
        var items = activeOrders.Select(x =>
        {
            var isExpired = x.ExpiresAt.HasValue && x.ExpiresAt.Value <= now;
            var isQrOrder = (x.IdempotencyKey != null &&
                x.IdempotencyKey.StartsWith("qr:", StringComparison.OrdinalIgnoreCase)) ||
                x.Status is "QrInitiating" or "QrIssued";
            var isLinked = linkedOrderIds.Contains(x.Id);
            var envAllowed = IsFinancialEnvironmentAllowed(x.Mode);
            var isTerminationPending = x.Status == "TerminationRequested";
            var hasValidSession = !isLinked && x.Status == "Pending" &&
                !string.IsNullOrWhiteSpace(x.PaymentSessionId) && !isExpired && envAllowed;
            var canResumeCheckout = hasValidSession && !isQrOrder;
            var canResumeQr = hasValidSession && isQrOrder;
            var canResumePayment = canResumeCheckout || canResumeQr;
            var canVerify = !isLinked && x.CashfreeCredentialId is > 0 &&
                !string.IsNullOrWhiteSpace(x.GatewayOrderId) &&
                x.Status is "Creating" or "Pending" or "QrInitiating" or "QrIssued" or "Expired" or "Failed" or "TerminationRequested";
            var canCancel = !isLinked && x.CashfreeCredentialId is > 0 &&
                !string.IsNullOrWhiteSpace(x.GatewayOrderId) && envAllowed &&
                IsCancelButtonAllowed(x);

            return new
            {
                x.LocalOrderId,
                gatewayOrderId = x.GatewayOrderId,
                x.Amount,
                x.Currency,
                x.Mode,
                x.Status,
                x.CreatedAt,
                x.ExpiresAt,
                isExpired,
                isQrOrder,
                isSandbox = x.Mode == PaymentModePolicy.TestMode,
                isTerminationPending,
                terminationRequested = isTerminationPending,
                requiresReconciliation = isTerminationPending || x.Status is "Creating" or "ReviewRequired",
                canResumeCheckout,
                canResumeQr,
                canResumePayment,
                paymentSessionId = (canResumeCheckout || canResumeQr) ? x.PaymentSessionId : null,
                canVerify,
                canCancel,
                canCancelOrder = canCancel,
                canRetryPayment = false,
                reservationReleased = false,
                paymentConfirmed = false
            };
        }).ToList();

        var activeLinks = await HospitalPaymentLink
            .ActiveCashfreeReservations(_db.HospitalPaymentLinks, hospitalId, bill.Id)
            .OrderByDescending(x => x.CreatedAtUtc)
            .ThenByDescending(x => x.Id)
            .ToListAsync(ct);

        var paymentLinks = activeLinks.Select(x =>
        {
            var envAllowed = IsFinancialEnvironmentAllowed(x.Mode);
            var canReconcile = envAllowed &&
                x.CashfreeCredentialId is > 0 &&
                !string.IsNullOrWhiteSpace(x.GatewayLinkId);
            var canRevoke = canReconcile &&
                x.GatewayIdempotencyKey is not null &&
                x.GatewayIdempotencyKey != Guid.Empty &&
                x.Status != HospitalPaymentLink.StatusPaid &&
                !x.HospitalPaymentOrderId.HasValue;

            return new
            {
                paymentLinkId = x.Id,
                x.GatewayLinkId,
                x.Amount,
                x.Currency,
                x.Mode,
                x.Status,
                x.GatewayStatus,
                x.CreatedAtUtc,
                x.ExpiresAtUtc,
                x.GatewayExpiresAtUtc,
                isExpired = x.IsExpired,
                isSandbox = x.Mode == PaymentModePolicy.TestMode,
                paymentLinkUrl = x.IsActive ? x.GatewayPaymentLinkUrl : null,
                canReconcile,
                canRevoke
            };
        }).ToList();

        return new OkObjectResult(new
        {
            billingId = bill.Id,
            totalAmount = bill.TotalAmount,
            paidAmount = balance!.AlreadyPaid,
            outstandingAmount = balance.Outstanding,
            reservedOrderAmount = balance.OrderReserved,
            reservedQrAmount = balance.LegacyQrReserved,
            reservedPaymentLinkAmount = balance.LinkReserved,
            reservedAmount = balance.TotalReserved,
            availableAmount = Math.Max(0m, balance.Available),
            orders = items,
            paymentLinks
        });
    }

    /// <summary>
    /// Cancels an unpaid hospital payment order after confirming Cashfree state:
    /// - ACTIVE (unpaid): terminates once with deterministic idempotency.
    /// - TERMINATION_REQUESTED: reconciles without re-PATCHing; returns 202 Waiting response if still processing.
    /// - TERMINATED / EXPIRED (zero live/incomplete/successful attempts): marks Cancelled and releases balance.
    /// - PAID / SUCCESS: never cancels; verifies and allocates payment onto the invoice.
    /// </summary>
    public async Task<IActionResult> CancelUnpaidOrderAsync(
        int hospitalId, Billing bill, HospitalPaymentOrder orderSnapshot, CancellationToken ct = default)
    {
        if (hospitalId <= 0 || bill == null || orderSnapshot == null ||
            bill.HospitalId != hospitalId || orderSnapshot.HospitalId != hospitalId ||
            orderSnapshot.BillingId != bill.Id || orderSnapshot.BranchId != bill.BranchId ||
            orderSnapshot.PatientId != bill.PatientId)
            return new ForbidResult();

        if (orderSnapshot.Currency != "INR" || orderSnapshot.Amount <= 0m ||
            decimal.Round(orderSnapshot.Amount, 2) != orderSnapshot.Amount ||
            orderSnapshot.CashfreeCredentialId is null or <= 0 ||
            string.IsNullOrWhiteSpace(orderSnapshot.GatewayOrderId))
        {
            return CreateRecoveryConflictResult(
                orderSnapshot, orderSnapshot.Status, null, null,
                requiresReconciliation: true, canCancelOrder: false, canVerify: false,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: false,
                "Order payment mapping is invalid for cancellation.");
        }

        if (!IsFinancialEnvironmentAllowed(orderSnapshot.Mode))
        {
            return CreateRecoveryConflictResult(
                orderSnapshot, orderSnapshot.Status, null, null,
                requiresReconciliation: false, canCancelOrder: false, canVerify: false,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: false,
                "Order mode does not match the configured financial environment.");
        }

        if (await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == orderSnapshot.Id, ct))
        {
            return CreateRecoveryConflictResult(
                orderSnapshot, orderSnapshot.Status, null, null,
                requiresReconciliation: false, canCancelOrder: false, canVerify: false,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: false,
                "Use payment link revocation for link-backed orders.");
        }

        if (orderSnapshot.Status == "Captured" ||
            await _db.HospitalPaymentTransactions.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == orderSnapshot.Id, ct))
        {
            return CreateRecoveryConflictResult(
                orderSnapshot, "Captured", "PAID", "SUCCESS",
                requiresReconciliation: false, canCancelOrder: false, canVerify: false,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: true, terminationRequested: false,
                "Order already has a captured payment transaction and cannot be cancelled.");
        }

        if (orderSnapshot.Status == "Cancelled")
        {
            var (canRetryAfterRelease, refreshedBalance) =
                await ComputeCanRetryPaymentAsync(hospitalId, bill, true, ct);
            return new OkObjectResult(new
            {
                orderSnapshot.LocalOrderId,
                gatewayOrderId = orderSnapshot.GatewayOrderId,
                status = "Cancelled",
                gatewayOrderStatus = "TERMINATED",
                gatewayPaymentStatus = (string?)null,
                terminationRequested = false,
                requiresReconciliation = false,
                canCancelOrder = false,
                canVerify = false,
                canResumePayment = false,
                canRetryPayment = canRetryAfterRelease,
                reservationReleased = true,
                reservationReleaseConfirmed = true,
                paymentConfirmed = false,
                availableAmount = refreshedBalance != null ? Math.Max(0m, refreshedBalance.Available) : (decimal?)null,
                reservedAmount = refreshedBalance?.TotalReserved,
                outstandingAmount = refreshedBalance?.Outstanding,
                message = "Payment order is already cancelled and its invoice balance has been released."
            });
        }

        if (!IsCancellableOrder(orderSnapshot))
        {
            return CreateRecoveryConflictResult(
                orderSnapshot, orderSnapshot.Status, null, null,
                requiresReconciliation: true, canCancelOrder: false, canVerify: true,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: false,
                "Order cannot be cancelled in its current state. Check payment status first.");
        }

        HospitalCashfreeGatewayService.OrderRecoveryInspection outcome;
        try
        {
            var keyBytes = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes("cancel-order:" + orderSnapshot.LocalOrderId));
            var cancelKey = new Guid(keyBytes.AsSpan(0, 16));

            outcome = await _gateway.InspectAndTerminateOrderAsync(
                hospitalId, orderSnapshot.Mode, orderSnapshot.GatewayOrderId,
                orderSnapshot.Amount, orderSnapshot.CashfreeCredentialId.Value,
                cancelKey, ct, AllowNotFoundOrder(orderSnapshot), orderSnapshot.CfOrderId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HospitalCashfreeGatewayService.CashfreeGatewayException cfEx)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(
                "Order cancellation Cashfree gateway error. HospitalId={HospitalId}, OrderId={OrderId}, HttpStatus={HttpStatus}, GatewayCode={GatewayCode}, GatewayMessage={GatewayMessage}, RequestId={RequestId}",
                hospitalId, orderSnapshot.Id, cfEx.HttpStatusCode, cfEx.GatewayCode, cfEx.GatewayMessage, cfEx.GatewayRequestId);
            return new ObjectResult(new
            {
                message = !string.IsNullOrWhiteSpace(cfEx.GatewayMessage)
                    ? $"Cashfree cancellation check failed ({cfEx.GatewayCode ?? $"HTTP {cfEx.HttpStatusCode}"}): {cfEx.GatewayMessage}"
                    : "Order cancellation could not be confirmed. Check payment status before retrying.",
                orderSnapshot.LocalOrderId,
                status = orderSnapshot.Status,
                gatewayHttpStatus = cfEx.HttpStatusCode,
                gatewayErrorCode = cfEx.GatewayCode,
                gatewayRequestId = cfEx.GatewayRequestId,
                terminationRequested = orderSnapshot.Status == "TerminationRequested",
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = true,
                canResumePayment = false,
                canRetryPayment = false,
                reservationReleased = false,
                paymentConfirmed = false
            })
            {
                StatusCode = cfEx.IsClientRejection ? 422 : 502
            };
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex,
                "Order cancellation rejected. HospitalId={HospitalId}, OrderId={OrderId}",
                hospitalId, orderSnapshot.Id);
            return CreateRecoveryConflictResult(
                orderSnapshot, orderSnapshot.Status, null, null,
                requiresReconciliation: true, canCancelOrder: false, canVerify: true,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: orderSnapshot.Status == "TerminationRequested",
                ex.Message);
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex,
                "Order cancellation outcome uncertain. HospitalId={HospitalId}, OrderId={OrderId}",
                hospitalId, orderSnapshot.Id);
            return new ObjectResult(new
            {
                message = "Order cancellation could not be confirmed. Check payment status before retrying.",
                orderSnapshot.LocalOrderId,
                status = orderSnapshot.Status,
                terminationRequested = orderSnapshot.Status == "TerminationRequested",
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = true,
                canResumePayment = false,
                canRetryPayment = false,
                reservationReleased = false,
                paymentConfirmed = false
            })
            {
                StatusCode = 502
            };
        }

        if (outcome.State == HospitalCashfreeGatewayService.OrderRecoveryState.Paid)
        {
            if (_allocation != null)
            {
                var allocResult = await _allocation.VerifyAndAllocateOrderAsync(
                    orderSnapshot, outcome.SuccessfulPaymentId, ct);
                _db.ChangeTracker.Clear();
                if (allocResult.StatusCode == 200)
                {
                    return new OkObjectResult(new
                    {
                        orderSnapshot.LocalOrderId,
                        gatewayOrderId = orderSnapshot.GatewayOrderId,
                        status = "Captured",
                        gatewayOrderStatus = outcome.GatewayOrderStatus,
                        gatewayPaymentStatus = outcome.GatewayPaymentStatus ?? "SUCCESS",
                        gatewayPaymentId = allocResult.GatewayPaymentId,
                        terminationRequested = false,
                        requiresReconciliation = false,
                        canCancelOrder = false,
                        canVerify = false,
                        canResumePayment = false,
                        canRetryPayment = false,
                        reservationReleased = false,
                        paymentConfirmed = true,
                        message = "Payment was already completed on Cashfree and has been verified and applied to this invoice."
                    });
                }
            }

            return CreateRecoveryConflictResult(
                orderSnapshot, orderSnapshot.Status, outcome.GatewayOrderStatus, outcome.GatewayPaymentStatus,
                requiresReconciliation: true, canCancelOrder: false, canVerify: true,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: false,
                outcome.ConflictMessage ?? "Cashfree recorded a completed payment for this order. Refresh payment status to apply it.");
        }

        if (outcome.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminationPending)
        {
            var (_, updatedPending, pendingConflict) = await MarkOrderTerminationRequestedUnderLockAsync(
                hospitalId, bill, orderSnapshot, ct);
            if (pendingConflict != null)
                return pendingConflict;

            if (updatedPending?.Status == "Cancelled")
            {
                var (canRetryAfterRelease, refreshedBalance) =
                    await ComputeCanRetryPaymentAsync(hospitalId, bill, true, ct);
                return new OkObjectResult(new
                {
                    orderSnapshot.LocalOrderId,
                    gatewayOrderId = orderSnapshot.GatewayOrderId,
                    status = "Cancelled",
                    gatewayOrderStatus = "TERMINATED",
                    gatewayPaymentStatus = (string?)null,
                    terminationRequested = false,
                    requiresReconciliation = false,
                    canCancelOrder = false,
                    canVerify = false,
                    canResumePayment = false,
                    canRetryPayment = canRetryAfterRelease,
                    reservationReleased = true,
                    reservationReleaseConfirmed = true,
                    paymentConfirmed = false,
                    availableAmount = refreshedBalance != null ? Math.Max(0m, refreshedBalance.Available) : (decimal?)null,
                    reservedAmount = refreshedBalance?.TotalReserved,
                    outstandingAmount = refreshedBalance?.Outstanding,
                    message = "Order cancelled and invoice balance released."
                });
            }

            if (updatedPending?.Status == "Captured")
            {
                var confirmed = _allocation != null &&
                    await _allocation.HasExactOrderAllocationAsync(updatedPending, ct);
                return CreateRecoveryConflictResult(
                    updatedPending,
                    confirmed ? "Captured" : "ReviewRequired",
                    "PAID",
                    "SUCCESS",
                    requiresReconciliation: !confirmed,
                    canCancelOrder: false,
                    canVerify: !confirmed,
                    canResumePayment: false,
                    canRetryPayment: false,
                    reservationReleased: false,
                    paymentConfirmed: confirmed,
                    terminationRequested: false,
                    confirmed
                        ? "Payment was completed on Cashfree and applied to this invoice."
                        : "Order is marked captured and requires allocation verification.");
            }

            return new ObjectResult(new
            {
                orderSnapshot.LocalOrderId,
                gatewayOrderId = orderSnapshot.GatewayOrderId,
                status = "TerminationRequested",
                gatewayOrderStatus = outcome.GatewayOrderStatus,
                gatewayPaymentStatus = outcome.GatewayPaymentStatus,
                terminationRequested = true,
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = true,
                canResumePayment = false,
                canRetryPayment = false,
                reservationReleased = false,
                reservationReleaseConfirmed = false,
                paymentConfirmed = false,
                message = "Waiting for Cashfree cancellation confirmation. Check payment status shortly instead of repeating cancellation."
            })
            {
                StatusCode = 202
            };
        }

        if (outcome.State != HospitalCashfreeGatewayService.OrderRecoveryState.TerminatedOrExpiredUnpaid)
        {
            return CreateRecoveryConflictResult(
                orderSnapshot, orderSnapshot.Status, outcome.GatewayOrderStatus, outcome.GatewayPaymentStatus,
                requiresReconciliation: true, canCancelOrder: false, canVerify: true,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: false,
                outcome.ConflictMessage ?? "Order has an unresolved or pending payment attempt; reconcile before cancelling.");
        }

        var (cancelled, current, conflictResult) = await MarkOrderCancelledUnderLockAsync(
            hospitalId, bill, orderSnapshot, ct);
        if (conflictResult != null)
            return conflictResult;

        var (canRetryCancelled, cancelledBalance) =
            await ComputeCanRetryPaymentAsync(hospitalId, bill, cancelled, ct);
        return new OkObjectResult(new
        {
            current!.LocalOrderId,
            gatewayOrderId = current.GatewayOrderId,
            status = "Cancelled",
            gatewayOrderStatus = outcome.GatewayOrderStatus,
            gatewayPaymentStatus = outcome.GatewayPaymentStatus,
            terminationRequested = false,
            requiresReconciliation = false,
            canCancelOrder = false,
            canVerify = false,
            canResumePayment = false,
            canRetryPayment = canRetryCancelled,
            reservationReleased = cancelled,
            reservationReleaseConfirmed = cancelled,
            paymentConfirmed = false,
            availableAmount = cancelledBalance != null ? Math.Max(0m, cancelledBalance.Available) : (decimal?)null,
            reservedAmount = cancelledBalance?.TotalReserved,
            outstandingAmount = cancelledBalance?.Outstanding,
            message = "Unpaid payment order cancelled and invoice reservation released."
        });
    }

    /// <summary>
    /// Reconciles an existing hospital Cashfree order (QR, Elements SDK, or Checkout)
    /// against Cashfree Get Order + Get Payments APIs, allocating verified payments
    /// or safely updating/releasing confirmed non-payable terminal orders.
    /// </summary>
    public async Task<IActionResult> ReconcileOrderAsync(
        int hospitalId,
        Billing bill,
        HospitalPaymentOrder order,
        bool isQr,
        bool waitForPayment,
        CancellationToken ct = default)
    {
        try
        {
            var allowNotFound = AllowNotFoundOrder(order);
            var inspection = await _gateway.InspectOrderRecoveryAsync(
                hospitalId, order.Mode, order.GatewayOrderId!, order.Amount,
                order.CashfreeCredentialId!.Value, ct, allowNotFound, order.CfOrderId);

            // Perform bounded non-mutating rechecks when Cashfree is mid-termination so a
            // newly finalised TERMINATED/EXPIRED state releases immediately without re-PATCHing.
            if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminationPending)
            {
                for (var recheck = 0;
                     inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminationPending && recheck < 2;
                     recheck++)
                {
                    await Task.Delay(150, ct);
                    inspection = await _gateway.InspectOrderRecoveryAsync(
                        hospitalId, order.Mode, order.GatewayOrderId!, order.Amount,
                        order.CashfreeCredentialId.Value, ct, allowNotFoundOrder: false, order.CfOrderId);
                }
            }

            if (inspection.GatewayOrderStatus == "NOT_FOUND")
            {
                if (order.Status == "Creating")
                {
                    await _db.HospitalPaymentOrders
                        .Where(x => x.Id == order.Id && x.HospitalId == hospitalId &&
                            x.Status == "Creating" && x.GatewayPaymentId == null)
                        .ExecuteUpdateAsync(setters => setters
                            .SetProperty(x => x.Status, "Failed"), ct);
                }

                return new OkObjectResult(new
                {
                    order.LocalOrderId,
                    gatewayOrderId = order.GatewayOrderId,
                    order.BillingId,
                    status = "Failed",
                    gatewayOrderStatus = "NOT_FOUND",
                    gatewayPaymentStatus = (string?)null,
                    qrAttemptExpired = true,
                    awaitingPayment = false,
                    terminationRequested = false,
                    requiresReconciliation = false,
                    paymentConfirmed = false,
                    reservationReleased = false,
                    reservationReleaseConfirmed = false,
                    billingStatus = bill.Status,
                    canCancelOrder = true,
                    canVerify = true,
                    canResumePayment = false,
                    canRetryPayment = false,
                    message = "Cashfree did not create this payment order. Cancel this unpaid request to release the balance or try generating a new QR."
                });
            }

            if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.Paid)
            {
                if (string.IsNullOrWhiteSpace(inspection.SuccessfulPaymentId))
                {
                    return new ConflictObjectResult(new
                    {
                        order.LocalOrderId,
                        gatewayOrderId = order.GatewayOrderId,
                        order.BillingId,
                        status = "ReviewRequired",
                        gatewayOrderStatus = inspection.GatewayOrderStatus,
                        gatewayPaymentStatus = inspection.GatewayPaymentStatus,
                        requiresReconciliation = true,
                        canCancelOrder = false,
                        canVerify = true,
                        canResumePayment = false,
                        canRetryPayment = false,
                        reservationReleased = false,
                        reservationReleaseConfirmed = false,
                        paymentConfirmed = false,
                        message = inspection.ConflictMessage ?? "Cashfree order is paid; verify gateway payment identity before allocation."
                    });
                }

                if (_allocation == null)
                    throw new InvalidOperationException("Payment allocation service is unavailable.");

                var allocResult = await _allocation.VerifyAndAllocateOrderAsync(order, inspection.SuccessfulPaymentId, ct);
                _db.ChangeTracker.Clear();
                if (allocResult.StatusCode != 200)
                {
                    return new ConflictObjectResult(new
                    {
                        order.LocalOrderId,
                        gatewayOrderId = order.GatewayOrderId,
                        order.BillingId,
                        status = "ReviewRequired",
                        gatewayOrderStatus = inspection.GatewayOrderStatus,
                        gatewayPaymentStatus = inspection.GatewayPaymentStatus,
                        requiresReconciliation = true,
                        canCancelOrder = false,
                        canVerify = true,
                        canResumePayment = false,
                        canRetryPayment = false,
                        reservationReleased = false,
                        reservationReleaseConfirmed = false,
                        paymentConfirmed = false,
                        message = allocResult.Message
                    });
                }

                var freshOrder = await _db.HospitalPaymentOrders.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == order.Id && x.HospitalId == hospitalId, ct);
                var freshBill = await _db.Billings.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == order.BillingId && x.HospitalId == hospitalId, ct);
                var confirmed = freshOrder != null && await _allocation.HasExactOrderAllocationAsync(freshOrder, ct);

                return new OkObjectResult(new
                {
                    order.LocalOrderId,
                    gatewayOrderId = order.GatewayOrderId,
                    gatewayPaymentId = freshOrder?.GatewayPaymentId ?? allocResult.GatewayPaymentId,
                    order.BillingId,
                    order.Amount,
                    order.Currency,
                    status = confirmed ? "Captured" : "ReviewRequired",
                    gatewayOrderStatus = inspection.GatewayOrderStatus,
                    gatewayPaymentStatus = "SUCCESS",
                    order.Mode,
                    expiresAt = freshOrder?.ExpiresAt ?? order.ExpiresAt,
                    isExpired = (freshOrder?.ExpiresAt ?? order.ExpiresAt) is DateTime exp && exp <= DateTime.UtcNow,
                    orderExpiresAtUtc = freshOrder?.ExpiresAt ?? order.ExpiresAt,
                    terminationRequested = false,
                    requiresReconciliation = !confirmed,
                    paymentConfirmed = confirmed,
                    requiresManualReview = !confirmed,
                    reservationReleased = false,
                    reservationReleaseConfirmed = false,
                    canCancelOrder = false,
                    canVerify = !confirmed,
                    canResumePayment = false,
                    canRetryPayment = false,
                    paidAt = freshOrder?.PaidAt,
                    billingStatus = freshBill?.Status ?? bill.Status,
                    paymentMode = freshBill?.PaymentMode ?? bill.PaymentMode,
                    message = confirmed
                        ? "Payment verified and allocated."
                        : "Payment requires reconciliation."
                });
            }

            if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminationPending)
            {
                var (_, lockedOrder, terminationConflict) =
                    await MarkOrderTerminationRequestedUnderLockAsync(hospitalId, bill, order, ct);
                if (terminationConflict != null)
                    return terminationConflict;

                var freshBill = await _db.Billings.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == order.BillingId && x.HospitalId == hospitalId, ct);

                if (lockedOrder?.Status == "Cancelled")
                {
                    var (canRetryAfterRelease, refreshedBalance) =
                        await ComputeCanRetryPaymentAsync(hospitalId, freshBill ?? bill, true, ct);
                    return new OkObjectResult(new
                    {
                        lockedOrder.LocalOrderId,
                        gatewayOrderId = lockedOrder.GatewayOrderId,
                        lockedOrder.BillingId,
                        status = "Cancelled",
                        gatewayOrderStatus = "TERMINATED",
                        gatewayPaymentStatus = inspection.GatewayPaymentStatus,
                        qrAttemptExpired = true,
                        awaitingPayment = false,
                        terminationRequested = false,
                        requiresReconciliation = false,
                        paymentConfirmed = false,
                        reservationReleased = true,
                        reservationReleaseConfirmed = true,
                        billingStatus = freshBill?.Status ?? bill.Status,
                        canCancelOrder = false,
                        canVerify = false,
                        canResumePayment = false,
                        canRetryPayment = canRetryAfterRelease,
                        availableAmount = refreshedBalance != null ? Math.Max(0m, refreshedBalance.Available) : (decimal?)null,
                        reservedAmount = refreshedBalance?.TotalReserved,
                        outstandingAmount = refreshedBalance?.Outstanding,
                        message = "Previous payment order is cancelled and its reservation has been released."
                    });
                }

                if (lockedOrder?.Status == "Captured")
                {
                    var confirmed = _allocation != null &&
                        await _allocation.HasExactOrderAllocationAsync(lockedOrder, ct);
                    return new OkObjectResult(new
                    {
                        lockedOrder.LocalOrderId,
                        gatewayOrderId = lockedOrder.GatewayOrderId,
                        lockedOrder.GatewayPaymentId,
                        lockedOrder.BillingId,
                        status = confirmed ? "Captured" : "ReviewRequired",
                        gatewayOrderStatus = "PAID",
                        gatewayPaymentStatus = "SUCCESS",
                        terminationRequested = false,
                        requiresReconciliation = !confirmed,
                        paymentConfirmed = confirmed,
                        reservationReleased = false,
                        reservationReleaseConfirmed = false,
                        billingStatus = freshBill?.Status ?? bill.Status,
                        canCancelOrder = false,
                        canVerify = !confirmed,
                        canResumePayment = false,
                        canRetryPayment = false,
                        message = confirmed ? "Payment verified and allocated." : "Payment requires reconciliation."
                    });
                }

                return new OkObjectResult(new
                {
                    order.LocalOrderId,
                    gatewayOrderId = order.GatewayOrderId,
                    order.BillingId,
                    status = "TerminationRequested",
                    gatewayOrderStatus = inspection.GatewayOrderStatus,
                    gatewayPaymentStatus = inspection.GatewayPaymentStatus,
                    qrAttemptExpired = false,
                    awaitingPayment = false,
                    terminationRequested = true,
                    requiresReconciliation = true,
                    paymentConfirmed = false,
                    reservationReleased = false,
                    reservationReleaseConfirmed = false,
                    billingStatus = freshBill?.Status ?? bill.Status,
                    canCancelOrder = false,
                    canVerify = true,
                    canResumePayment = false,
                    canRetryPayment = false,
                    message = "Waiting for Cashfree cancellation confirmation. Check payment status again shortly."
                });
            }

            if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminatedOrExpiredUnpaid)
            {
                var (cancelled, current, conflict) = await MarkOrderCancelledUnderLockAsync(hospitalId, bill, order, ct);
                if (conflict != null)
                    return conflict;

                var freshBill = await _db.Billings.AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Id == order.BillingId && x.HospitalId == hospitalId, ct);
                var (canRetryAfterRelease, refreshedBalance) =
                    await ComputeCanRetryPaymentAsync(hospitalId, freshBill ?? bill, cancelled, ct);
                return new OkObjectResult(new
                {
                    current!.LocalOrderId,
                    gatewayOrderId = current.GatewayOrderId,
                    current.BillingId,
                    status = "Cancelled",
                    gatewayOrderStatus = inspection.GatewayOrderStatus,
                    gatewayPaymentStatus = inspection.GatewayPaymentStatus,
                    qrAttemptExpired = true,
                    awaitingPayment = false,
                    terminationRequested = false,
                    requiresReconciliation = false,
                    paymentConfirmed = false,
                    reservationReleased = cancelled,
                    reservationReleaseConfirmed = cancelled,
                    billingStatus = freshBill?.Status ?? bill.Status,
                    canCancelOrder = false,
                    canVerify = false,
                    canResumePayment = false,
                    canRetryPayment = canRetryAfterRelease,
                    availableAmount = refreshedBalance != null ? Math.Max(0m, refreshedBalance.Available) : (decimal?)null,
                    reservedAmount = refreshedBalance?.TotalReserved,
                    outstandingAmount = refreshedBalance?.Outstanding,
                    message = "Previous payment order is terminated or expired on Cashfree and its reservation has been released. You can generate a new UPI QR or retry payment."
                });
            }

            var remoteOrder = inspection.RawOrder!.Value;
            var recoveredSessionId = remoteOrder.TryGetProperty("payment_session_id", out var psEl) &&
                                     psEl.ValueKind == JsonValueKind.String &&
                                     !string.IsNullOrWhiteSpace(psEl.GetString())
                ? psEl.GetString()
                : order.PaymentSessionId;
            var recoveredCfOrderId = remoteOrder.TryGetProperty("cf_order_id", out var cfEl)
                ? (cfEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(cfEl.GetString())
                    ? cfEl.GetString()!.Trim()
                    : cfEl.ValueKind == JsonValueKind.Number
                        ? cfEl.GetRawText()
                        : order.CfOrderId)
                : order.CfOrderId;
            DateTime? recoveredExpiresAt = order.ExpiresAt;
            if (remoteOrder.TryGetProperty("order_expiry_time", out var expEl) &&
                expEl.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(expEl.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsedExp))
            {
                recoveredExpiresAt = parsedExp.UtcDateTime;
            }

            var effectiveStatus = order.Status;
            if (effectiveStatus == "Creating" &&
                inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.ActivePayable)
            {
                await _db.HospitalPaymentOrders
                    .Where(x => x.Id == order.Id && x.HospitalId == hospitalId && x.Status == "Creating")
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.PaymentSessionId, recoveredSessionId)
                        .SetProperty(x => x.CfOrderId, recoveredCfOrderId)
                        .SetProperty(x => x.ExpiresAt, recoveredExpiresAt)
                        .SetProperty(x => x.Status, "Pending"), ct);
                effectiveStatus = "Pending";
            }

            if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.HasPendingOrUncertainPayment ||
                inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.Uncertain)
            {
                return new OkObjectResult(new
                {
                    order.LocalOrderId,
                    gatewayOrderId = order.GatewayOrderId,
                    order.BillingId,
                    status = effectiveStatus,
                    gatewayOrderStatus = inspection.GatewayOrderStatus,
                    gatewayPaymentStatus = inspection.GatewayPaymentStatus,
                    qrAttemptExpired = false,
                    awaitingPayment = true,
                    terminationRequested = effectiveStatus == "TerminationRequested",
                    requiresReconciliation = true,
                    paymentConfirmed = false,
                    reservationReleased = false,
                    reservationReleaseConfirmed = false,
                    billingStatus = bill.Status,
                    canCancelOrder = false,
                    canVerify = true,
                    canResumePayment = false,
                    canRetryPayment = false,
                    message = inspection.ConflictMessage ?? "Cashfree payment attempt is pending confirmation. Check payment status again shortly."
                });
            }

            // ActivePayable with zero live/pending/incomplete attempts.
            var hasAttemptList = inspection.RawPayments.HasValue &&
                inspection.RawPayments.Value.ValueKind == JsonValueKind.Array &&
                inspection.RawPayments.Value.GetArrayLength() > 0;
            var neverIssuedLegacyQr = isQr && effectiveStatus == "QrInitiating" &&
                string.IsNullOrWhiteSpace(order.GatewayPaymentId) && !hasAttemptList;
            var qrAttemptExpired = inspection.HasTerminalFailedAttempt || neverIssuedLegacyQr;

            if (qrAttemptExpired && effectiveStatus is "Creating" or "QrInitiating" or "QrIssued" or "Pending")
            {
                await _db.HospitalPaymentOrders
                    .Where(x => x.Id == order.Id && x.HospitalId == hospitalId &&
                        x.Status == effectiveStatus && x.GatewayPaymentId == order.GatewayPaymentId)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.Status, "Failed"), ct);
                effectiveStatus = "Failed";
            }
            else if (effectiveStatus == "TerminationRequested")
            {
                // Order unexpectedly remained ACTIVE on Cashfree while no live termination is in progress.
                await _db.HospitalPaymentOrders
                    .Where(x => x.Id == order.Id && x.HospitalId == hospitalId &&
                        x.Status == "TerminationRequested")
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(x => x.PaymentSessionId, recoveredSessionId)
                        .SetProperty(x => x.ExpiresAt, recoveredExpiresAt)
                        .SetProperty(x => x.Status, "Pending"), ct);
                effectiveStatus = "Pending";
            }

            var sessionExpiredByClock = recoveredExpiresAt.HasValue && recoveredExpiresAt.Value <= DateTime.UtcNow;
            var canResume = !sessionExpiredByClock &&
                !string.IsNullOrWhiteSpace(recoveredSessionId) &&
                IsFinancialEnvironmentAllowed(order.Mode);

            var statusMessage = neverIssuedLegacyQr
                ? "The previous UPI QR session was not completed at Cashfree. Resume QR or cancel this unpaid request."
                : qrAttemptExpired
                    ? "The previous payment attempt did not complete. You can resume the active session or cancel this unpaid request."
                    : waitForPayment
                        ? "Awaiting completed payment from Cashfree."
                        : "Cashfree payment session is active and unpaid. Resume payment or cancel this unpaid request to release the balance.";

            return new OkObjectResult(new
            {
                order.LocalOrderId,
                gatewayOrderId = order.GatewayOrderId,
                order.BillingId,
                status = effectiveStatus,
                gatewayOrderStatus = inspection.GatewayOrderStatus,
                gatewayPaymentStatus = inspection.GatewayPaymentStatus,
                paymentSessionId = canResume ? recoveredSessionId : null,
                mode = order.Mode,
                amount = order.Amount,
                currency = order.Currency,
                qrAttemptExpired,
                awaitingPayment = !qrAttemptExpired,
                terminationRequested = false,
                requiresReconciliation = false,
                paymentConfirmed = false,
                reservationReleased = false,
                reservationReleaseConfirmed = false,
                billingStatus = bill.Status,
                canCancelOrder = true,
                canVerify = true,
                canResumePayment = canResume,
                canRetryPayment = false,
                message = statusMessage
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (HospitalCashfreeGatewayService.CashfreeGatewayException cfEx)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(
                "Order recovery Cashfree error. HospitalId={HospitalId}, OrderId={OrderId}, HttpStatus={HttpStatus}, GatewayCode={GatewayCode}, GatewayMessage={GatewayMessage}, RequestId={RequestId}",
                hospitalId, order.Id, cfEx.HttpStatusCode, cfEx.GatewayCode, cfEx.GatewayMessage, cfEx.GatewayRequestId);
            return new ObjectResult(new
            {
                status = "ReviewRequired",
                paymentConfirmed = false,
                reservationReleased = false,
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = true,
                canResumePayment = false,
                canRetryPayment = false,
                order.LocalOrderId,
                gatewayHttpStatus = cfEx.HttpStatusCode,
                gatewayErrorCode = cfEx.GatewayCode,
                gatewayRequestId = cfEx.GatewayRequestId,
                message = !string.IsNullOrWhiteSpace(cfEx.GatewayMessage)
                    ? $"Cashfree recovery check failed ({cfEx.GatewayCode ?? $"HTTP {cfEx.HttpStatusCode}"}): {cfEx.GatewayMessage}"
                    : "Recovery outcome unavailable. Check the existing order before retrying."
            })
            {
                StatusCode = cfEx.IsClientRejection ? 422 : 502
            };
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning("Order recovery failed. HospitalId={HospitalId}, OrderId={OrderId}, ErrorType={ErrorType}",
                hospitalId, order.Id, ex.GetType().Name);
            return new ObjectResult(new
            {
                status = "ReviewRequired",
                paymentConfirmed = false,
                reservationReleased = false,
                requiresReconciliation = true,
                canCancelOrder = false,
                canVerify = true,
                canResumePayment = false,
                canRetryPayment = false,
                order.LocalOrderId,
                message = "Recovery outcome unavailable. Check the existing order before retrying."
            })
            {
                StatusCode = 502
            };
        }
    }

    /// <summary>
    /// Performs background cancellation reconciliation for a locally TerminationRequested hospital
    /// payment order: validates order, bill, credential, and ledger invariants, verifies gateway
    /// status + payment attempts without issuing repeat PATCH termination requests, and finalizes
    /// cancellation only after confirming non-payable terminal status under a serializable lock.
    /// </summary>
    public async Task<BackgroundCancellationRecoveryResult> RecoverTerminationPendingOrderAsync(
        int hospitalId,
        long orderId,
        CancellationToken ct = default)
    {
        if (hospitalId <= 0 || orderId <= 0)
        {
            return new BackgroundCancellationRecoveryResult(
                "Skipped", "Unknown", null, null, null, false,
                "Invalid hospital or order ID.");
        }

        var order = await _db.HospitalPaymentOrders.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == orderId && x.HospitalId == hospitalId, ct);

        if (order == null)
        {
            return new BackgroundCancellationRecoveryResult(
                "Skipped", "Missing", null, null, null, false,
                "Hospital payment order not found.");
        }

        if (order.Status == "Cancelled")
        {
            return new BackgroundCancellationRecoveryResult(
                "AlreadyCancelled", "Cancelled", "TERMINATED", null, null, true,
                "Order was already cancelled.");
        }

        if (order.Status == "Captured")
        {
            return new BackgroundCancellationRecoveryResult(
                "AlreadyCaptured", "Captured", "PAID", "SUCCESS", order.GatewayPaymentId, false,
                "Order is already captured.");
        }

        if (order.Status != "TerminationRequested")
        {
            return new BackgroundCancellationRecoveryResult(
                "Skipped", order.Status, null, null, order.GatewayPaymentId, false,
                $"Order status ({order.Status}) is not pending termination.");
        }

        var bill = await _db.Billings.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == order.BillingId && x.HospitalId == hospitalId, ct);

        if (bill == null ||
            bill.BranchId != order.BranchId ||
            bill.PatientId != order.PatientId ||
            order.Currency != "INR" ||
            order.Amount <= 0m ||
            decimal.Round(order.Amount, 2) != order.Amount ||
            string.IsNullOrWhiteSpace(order.GatewayOrderId) ||
            order.CashfreeCredentialId is null or <= 0 ||
            !PaymentModePolicy.IsValidMode(order.Mode) ||
            !IsFinancialEnvironmentAllowed(order.Mode))
        {
            return new BackgroundCancellationRecoveryResult(
                "RetainedUnresolved", order.Status, null, null, null, false,
                "Order billing, amount, credential, or environment validation failed; reservation retained.");
        }

        var credential = await _db.CashfreeMerchantCredentials.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == order.CashfreeCredentialId.Value, ct);
        if (credential == null ||
            !credential.IsVerified ||
            !credential.HasStoredCredentials() ||
            !credential.MatchesHistoricalPayment(
                CashfreeMerchantCredential.MerchantTypeHospital, hospitalId, order.Mode))
        {
            return new BackgroundCancellationRecoveryResult(
                "RetainedUnresolved", order.Status, null, null, null, false,
                "Pinned Cashfree merchant credential could not be verified; reservation retained.");
        }

        if (await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == order.Id, ct) ||
            await _db.HospitalPaymentTransactions.AsNoTracking().AnyAsync(x =>
                x.HospitalPaymentOrderId == order.Id ||
                (order.GatewayOrderId != null && x.GatewayOrderId == order.GatewayOrderId), ct) ||
            await _db.PatientAppointmentPayments.AsNoTracking().AnyAsync(x =>
                x.HospitalLocalOrderId == order.LocalOrderId &&
                x.HospitalId == hospitalId &&
                (x.GatewayPaymentVerified || x.AllocationCompleted || x.Status == "Captured"), ct))
        {
            return new BackgroundCancellationRecoveryResult(
                "RetainedUnresolved", order.Status, null, null, null, false,
                "Linked payment link or captured transaction already exists; reservation retained.");
        }

        HospitalCashfreeGatewayService.OrderRecoveryInspection inspection;
        try
        {
            inspection = await _gateway.InspectOrderRecoveryAsync(
                hospitalId,
                order.Mode,
                order.GatewayOrderId,
                order.Amount,
                order.CashfreeCredentialId.Value,
                ct,
                allowNotFoundOrder: false,
                expectedCfOrderId: order.CfOrderId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _db.ChangeTracker.Clear();
            _logger.LogWarning(ex,
                "Background cancellation gateway inspection failed; reservation retained. HospitalId={HospitalId}, OrderId={OrderId}, LocalOrderId={LocalOrderId}",
                hospitalId, order.Id, order.LocalOrderId);
            return new BackgroundCancellationRecoveryResult(
                "RetainedUnresolved", order.Status, null, null, null, false,
                "Gateway lookup failed or timed out; reservation retained.");
        }

        if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.Paid)
        {
            return new BackgroundCancellationRecoveryResult(
                "PaidNeedsAllocation",
                order.Status,
                inspection.GatewayOrderStatus,
                inspection.GatewayPaymentStatus,
                inspection.SuccessfulPaymentId,
                false,
                inspection.ConflictMessage ?? "Cashfree order is paid; route to verified payment allocation.");
        }

        if (inspection.State == HospitalCashfreeGatewayService.OrderRecoveryState.TerminationPending)
        {
            return new BackgroundCancellationRecoveryResult(
                "StillTerminationPending",
                order.Status,
                inspection.GatewayOrderStatus,
                inspection.GatewayPaymentStatus,
                null,
                false,
                "Cashfree still reports TERMINATION_REQUESTED; reservation retained.");
        }

        if (inspection.State != HospitalCashfreeGatewayService.OrderRecoveryState.TerminatedOrExpiredUnpaid)
        {
            return new BackgroundCancellationRecoveryResult(
                "RetainedUnresolved",
                order.Status,
                inspection.GatewayOrderStatus,
                inspection.GatewayPaymentStatus,
                null,
                false,
                inspection.ConflictMessage ?? "Order is active or has unresolved payment attempts; reservation retained.");
        }

        var (cancelled, current, _) = await MarkOrderCancelledUnderLockAsync(hospitalId, bill, order, ct);
        if (!cancelled || current == null)
        {
            var latest = await _db.HospitalPaymentOrders.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == order.Id && x.HospitalId == hospitalId, ct);
            if (latest?.Status == "Captured")
            {
                return new BackgroundCancellationRecoveryResult(
                    "AlreadyCaptured", "Captured", "PAID", "SUCCESS", latest.GatewayPaymentId, false,
                    "Order was concurrently captured and never cancelled.");
            }
            if (latest?.Status == "Cancelled")
            {
                return new BackgroundCancellationRecoveryResult(
                    "AlreadyCancelled", "Cancelled", inspection.GatewayOrderStatus, inspection.GatewayPaymentStatus, null, true,
                    "Order was concurrently cancelled.");
            }
            return new BackgroundCancellationRecoveryResult(
                "RetainedUnresolved",
                latest?.Status ?? order.Status,
                inspection.GatewayOrderStatus,
                inspection.GatewayPaymentStatus,
                null,
                false,
                "Local cancellation lock detected a concurrent state or payment change; reservation retained.");
        }

        return new BackgroundCancellationRecoveryResult(
            "Cancelled",
            "Cancelled",
            inspection.GatewayOrderStatus,
            inspection.GatewayPaymentStatus,
            null,
            true,
            "Verified unpaid terminated/expired order cancelled and reservation released.");
    }

    private async Task<(bool Cancelled, HospitalPaymentOrder? Current, IActionResult? Conflict)>
        MarkOrderCancelledUnderLockAsync(
            int hospitalId,
            Billing bill,
            HospitalPaymentOrder orderSnapshot,
            CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var current = (await _db.HospitalPaymentOrders
            .FromSqlInterpolated($"SELECT * FROM HospitalPaymentOrders WHERE Id = {orderSnapshot.Id} AND HospitalId = {hospitalId} FOR UPDATE")
            .ToListAsync(ct))
            .SingleOrDefault();

        if (current == null || current.BillingId != bill.Id ||
            current.BranchId != bill.BranchId || current.PatientId != bill.PatientId ||
            current.Amount != orderSnapshot.Amount ||
            current.Currency != "INR" ||
            current.Mode != orderSnapshot.Mode ||
            current.GatewayOrderId != orderSnapshot.GatewayOrderId ||
            current.CashfreeCredentialId != orderSnapshot.CashfreeCredentialId ||
            current.CfOrderId != orderSnapshot.CfOrderId)
        {
            return (false, null, CreateRecoveryConflictResult(
                orderSnapshot, orderSnapshot.Status, null, null,
                requiresReconciliation: true, canCancelOrder: false, canVerify: true,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: false,
                "Order changed during cancellation. Reload and check status."));
        }

        await _db.Entry(current).ReloadAsync(ct);

        if (current.Status == "Cancelled")
        {
            await tx.CommitAsync(ct);
            _db.Entry(current).State = EntityState.Detached;
            return (true, current, null);
        }

        if (!IsCancellableOrder(current) ||
            await _db.HospitalPaymentLinks.AsNoTracking().AnyAsync(x => x.HospitalPaymentOrderId == current.Id, ct) ||
            await _db.HospitalPaymentTransactions.AsNoTracking().AnyAsync(x =>
                x.HospitalPaymentOrderId == current.Id ||
                (current.GatewayOrderId != null && x.GatewayOrderId == current.GatewayOrderId), ct))
        {
            var confirmed = current.Status == "Captured";
            _db.Entry(current).State = EntityState.Detached;
            return (false, current, CreateRecoveryConflictResult(
                current, current.Status, null, null,
                requiresReconciliation: !confirmed, canCancelOrder: false, canVerify: !confirmed,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: confirmed, terminationRequested: false,
                "Order state changed during cancellation. Reservation retained."));
        }

        var linkedAttempts = await _db.PatientAppointmentPayments
            .FromSqlInterpolated($"SELECT * FROM PatientAppointmentPayments WHERE HospitalLocalOrderId = {current.LocalOrderId} AND HospitalId = {hospitalId} AND BillingId = {bill.Id} FOR UPDATE")
            .ToListAsync(ct);

        if (linkedAttempts.Any(x => x.GatewayPaymentVerified || x.AllocationCompleted || x.Status == "Captured"))
        {
            _db.Entry(current).State = EntityState.Detached;
            return (false, current, CreateRecoveryConflictResult(
                current, current.Status, null, null,
                requiresReconciliation: true, canCancelOrder: false, canVerify: true,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: false,
                "Linked appointment payment requires reconciliation. Reservation retained."));
        }

        var now = DateTime.UtcNow;
        foreach (var attempt in linkedAttempts)
        {
            attempt.Status = "Cancelled";
            attempt.UpdatedAtUtc = now;
        }

        current.Status = "Cancelled";
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        _db.Entry(current).State = EntityState.Detached;
        return (true, current, null);
    }

    private async Task<(bool Updated, HospitalPaymentOrder? Current, IActionResult? Conflict)>
        MarkOrderTerminationRequestedUnderLockAsync(
            int hospitalId,
            Billing bill,
            HospitalPaymentOrder orderSnapshot,
            CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var current = (await _db.HospitalPaymentOrders
            .FromSqlInterpolated($"SELECT * FROM HospitalPaymentOrders WHERE Id = {orderSnapshot.Id} AND HospitalId = {hospitalId} FOR UPDATE")
            .ToListAsync(ct))
            .SingleOrDefault();

        if (current == null || current.BillingId != bill.Id ||
            current.BranchId != bill.BranchId || current.PatientId != bill.PatientId ||
            current.Amount != orderSnapshot.Amount)
        {
            return (false, null, CreateRecoveryConflictResult(
                orderSnapshot, orderSnapshot.Status, null, null,
                requiresReconciliation: true, canCancelOrder: false, canVerify: true,
                canResumePayment: false, canRetryPayment: false, reservationReleased: false,
                paymentConfirmed: false, terminationRequested: false,
                "Order changed while updating termination state. Reload and check status."));
        }

        await _db.Entry(current).ReloadAsync(ct);

        if (current.Status is "Captured" or "Cancelled" or "ReviewRequired")
        {
            await tx.CommitAsync(ct);
            _db.Entry(current).State = EntityState.Detached;
            return (false, current, null);
        }

        if (current.Status != "TerminationRequested")
        {
            current.Status = "TerminationRequested";
            await _db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        _db.Entry(current).State = EntityState.Detached;
        return (true, current, null);
    }

    private static IActionResult CreateRecoveryConflictResult(
        HospitalPaymentOrder order,
        string status,
        string? gatewayOrderStatus,
        string? gatewayPaymentStatus,
        bool requiresReconciliation,
        bool canCancelOrder,
        bool canVerify,
        bool canResumePayment,
        bool canRetryPayment,
        bool reservationReleased,
        bool paymentConfirmed,
        bool terminationRequested,
        string message,
        InvoiceBalanceSummary? refreshedBalance = null) =>
        new ConflictObjectResult(new
        {
            localOrderId = order.LocalOrderId,
            gatewayOrderId = order.GatewayOrderId,
            status,
            gatewayOrderStatus,
            gatewayPaymentStatus,
            terminationRequested,
            requiresReconciliation,
            canCancelOrder,
            canVerify,
            canResumePayment,
            canRetryPayment,
            reservationReleased,
            reservationReleaseConfirmed = reservationReleased,
            paymentConfirmed,
            availableAmount = refreshedBalance != null ? Math.Max(0m, refreshedBalance.Available) : (decimal?)null,
            reservedAmount = refreshedBalance?.TotalReserved,
            outstandingAmount = refreshedBalance?.Outstanding,
            message
        });

    private static bool IsCancellableOrder(HospitalPaymentOrder order) =>
        order.Status is "Creating" or "Pending" or "QrInitiating" or "QrIssued" or "Expired" or "Failed" or "TerminationRequested";

    private static bool IsCancelButtonAllowed(HospitalPaymentOrder order) =>
        order.Status is "Creating" or "Pending" or "QrInitiating" or "QrIssued" or "Expired" or "Failed";
}
