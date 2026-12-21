using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Controllers;
using AuthDemo.Data;
using AuthDemo.Models;
using AuthDemo.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AuthDemo.Tests;

internal sealed class MySqlForUpdateStripperInterceptor : DbCommandInterceptor
{
    private static readonly Regex ForUpdateRegex = new(
        @"\s+FOR\s+UPDATE\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static void NormalizeCommand(DbCommand command)
    {
        if (!string.IsNullOrEmpty(command.CommandText) &&
            command.CommandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase))
        {
            command.CommandText = ForUpdateRegex.Replace(command.CommandText, string.Empty);
        }
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        NormalizeCommand(command);
        return base.ReaderExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        NormalizeCommand(command);
        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result)
    {
        NormalizeCommand(command);
        return base.NonQueryExecuting(command, eventData, result);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        NormalizeCommand(command);
        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}

internal sealed class TestHostEnvironment : IHostEnvironment
{
    public TestHostEnvironment(string environmentName = "Production")
    {
        EnvironmentName = environmentName;
    }

    public string EnvironmentName { get; set; }
    public string ApplicationName { get; set; } = "Adminclinic";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _responder;

    public List<HttpRequestMessage> Requests { get; } = new();
    public List<(string Method, string Uri, string? Body)> CapturedCalls { get; } = new();

    public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : this(req => Task.FromResult(responder(req)))
    {
    }

    public StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder)
    {
        _responder = responder;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        string? body = null;
        if (request.Content != null)
            body = await request.Content.ReadAsStringAsync(cancellationToken);

        lock (CapturedCalls)
        {
            Requests.Add(request);
            CapturedCalls.Add((request.Method.Method, request.RequestUri?.ToString() ?? "", body));
        }

        return await _responder(request);
    }

    protected override void Dispose(bool disposing)
    {
        // Intentionally kept alive across multiple CreateClient("CashfreePG").Dispose() calls.
    }

    public static HttpResponseMessage Json(
        object payload,
        HttpStatusCode status = HttpStatusCode.OK,
        Dictionary<string, string>? headers = null)
    {
        var msg = new HttpResponseMessage(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        if (headers != null)
        {
            foreach (var (key, value) in headers)
                msg.Headers.TryAddWithoutValidation(key, value);
        }
        return msg;
    }
}

internal sealed class StubHttpClientFactory : IHttpClientFactory
{
    private readonly HttpMessageHandler _handler;

    public StubHttpClientFactory(HttpMessageHandler handler)
    {
        _handler = handler;
    }

    public HttpClient CreateClient(string name)
        => new(_handler, disposeHandler: false);
}

internal sealed class SqliteDecimalSumModelCustomizer : RelationalModelCustomizer
{
    public SqliteDecimalSumModelCustomizer(ModelCustomizerDependencies dependencies)
        : base(dependencies)
    {
    }

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        if (context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
        {
            var decConverter = new ValueConverter<decimal, double>(
                v => (double)v,
                v => (decimal)v);
            var nullableDecConverter = new ValueConverter<decimal?, double?>(
                v => v.HasValue ? (double)v.Value : null,
                v => v.HasValue ? (decimal)v.Value : null);

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(decimal))
                        property.SetValueConverter(decConverter);
                    else if (property.ClrType == typeof(decimal?))
                        property.SetValueConverter(nullableDecConverter);
                }
            }
        }
    }
}

internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Entries { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);
    public void Dispose() { }

    private sealed class CapturingLogger : ILogger
    {
        private readonly string _category;
        private readonly ConcurrentQueue<string> _entries;

        public CapturingLogger(string category, ConcurrentQueue<string> entries)
        {
            _category = category;
            _entries = entries;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var msg = $"[{logLevel}] {_category}: {formatter(state, exception)}";
            if (exception != null) msg += $" | EX: {exception}";
            _entries.Enqueue(msg);
        }
    }
}

internal sealed class TestCmsFixture : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteConnection _keeperConnection;
    private readonly MySqlForUpdateStripperInterceptor _interceptor = new();
    public CapturingLoggerProvider LoggerProvider { get; } = new();
    public EphemeralDataProtectionProvider DataProtection { get; } = new();
    public CashfreeCredentialStore CredentialStore { get; }
    public CashfreeCredentialStoreService CredentialStoreService { get; }
    public StubHttpMessageHandler HttpHandler { get; private set; }
    public string Mode { get; }
    public IConfiguration Configuration { get; }
    public IHostEnvironment HostEnvironment { get; }
    public ServiceProvider Services { get; }

    public string DumpLogs() => string.Join(Environment.NewLine, LoggerProvider.Entries);

    public TestCmsFixture(
        string mode = "Live",
        string? hostEnvironmentName = null,
        Func<HttpRequestMessage, HttpResponseMessage>? httpResponder = null,
        Dictionary<string, string?>? extraConfig = null)
    {
        Mode = mode;
        HostEnvironment = new TestHostEnvironment(
            hostEnvironmentName ?? (mode == "Test" ? Environments.Development : Environments.Production));

        _dbPath = Path.Combine(Path.GetTempPath(), $"cms-test-{Guid.NewGuid():N}.db");
        var connString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        _keeperConnection = new SqliteConnection(connString);
        _keeperConnection.Open();
        using (var pragma = _keeperConnection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=5000;";
            pragma.ExecuteNonQuery();
        }

        CredentialStore = new CashfreeCredentialStore(DataProtection);
        CredentialStoreService = new CashfreeCredentialStoreService(DataProtection);

        HttpHandler = new StubHttpMessageHandler(httpResponder ?? (_ => StubHttpMessageHandler.Json(new { })));

        var configDict = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Payments:Cashfree:WebhookMode"] = mode,
            ["Payments:Cashfree:DefaultWebhookMode"] = mode,
            ["Payments:CmsOwner:WebhookMode"] = mode,
            ["Payments:HospitalPaymentLinks:Enabled"] = "true",
            ["Payments:CmsOwner:WebhookUrlTemplate"] = "https://pulseleef.com/api/cms/subscription-payments/webhook/{mode}",
            ["Payments:CmsOwner:ReturnUrlTemplate"] = "https://pulseleef.com/subscription?order_id={order_id}",
            ["Payments:Hospital:WebhookUrlTemplate"] = "https://pulseleef.com/api/hospital-payments/webhooks/cashfree/{mode}",
            ["Payments:Hospital:ReturnUrlTemplate"] = "https://pulseleef.com/billing?order_id={order_id}",
            ["Payments:CashfreeWebhookUrl"] = "https://pulseleef.com/api/payments/cashfree/webhook"
        };

        if (mode == "Test")
        {
            configDict["Payments:SandboxIsolation:Server"] = _keeperConnection.DataSource;
            configDict["Payments:SandboxIsolation:Database"] = _keeperConnection.Database;
        }

        if (extraConfig != null)
        {
            foreach (var kv in extraConfig)
                configDict[kv.Key] = kv.Value;
        }

        Configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configDict)
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(Configuration);
        services.AddSingleton(HostEnvironment);
        services.AddSingleton<IDataProtectionProvider>(DataProtection);
        services.AddSingleton(CredentialStore);
        services.AddSingleton(CredentialStoreService);
        services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(HttpHandler));
        services.AddLogging(b => b.AddProvider(LoggerProvider));

        services.AddDbContext<AppDbContext>(options =>
            options.UseSqlite(connString)
                   .ReplaceService<IModelCustomizer, SqliteDecimalSumModelCustomizer>()
                   .AddInterceptors(_interceptor));

        services.AddScoped<NotificationService>();
        services.AddScoped<PaymentMerchantRouter>();
        services.AddScoped<HospitalCashfreeGatewayService>();
        services.AddScoped<HospitalPaymentOrderService>();
        services.AddScoped<HospitalPaymentAllocationService>();
        services.AddScoped<HospitalPaymentLinkService>();
        services.AddScoped<HospitalRefundReconciliationService>();
        services.AddScoped<HospitalPaymentWebhookService>();
        services.AddScoped<HospitalPaymentRecoveryLockService>();
        services.AddScoped<HospitalPaymentRecoveryService>();
        services.AddScoped<HospitalPaymentRecoveryExecutor>();
        services.AddSingleton<HospitalReconciliationDiscoveryWorker>();
        services.AddScoped<CmsSubscriptionCashfreeService>();
        services.AddScoped<CmsCashfreeWebhookVerifier>();
        services.AddScoped<CmsCashfreeReconciliationService>();
        services.AddScoped<CmsSubscriptionWebhookProcessor>();

        Services = services.BuildServiceProvider();

        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ddl = db.Database.GenerateCreateScript()
            .Replace("\"RowVersion\" BLOB NOT NULL,", "\"RowVersion\" BLOB NOT NULL DEFAULT (randomblob(8)),", StringComparison.Ordinal);
        foreach (var stmt in ddl.Split(new[] { ";\r\n", ";\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = stmt.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                db.Database.ExecuteSqlRaw(trimmed);
        }
    }

    public IServiceScope CreateScope() => Services.CreateScope();

    public static string SignWebhook(string secretKey, string rawBody, long unixTimestampSeconds)
    {
        var payload = unixTimestampSeconds.ToString() + rawBody;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secretKey));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    public static DefaultHttpContext BuildWebhookHttpContext(
        string rawBody,
        string signature,
        string timestamp,
        string webhookVersion = "2026-01-01")
    {
        var bytes = Encoding.UTF8.GetBytes(rawBody);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = "POST";
        httpContext.Request.ContentType = "application/json";
        httpContext.Request.Body = new MemoryStream(bytes);
        httpContext.Request.ContentLength = bytes.Length;
        httpContext.Request.Headers["x-webhook-signature"] = signature;
        httpContext.Request.Headers["x-webhook-timestamp"] = timestamp;
        httpContext.Request.Headers["x-webhook-version"] = webhookVersion;
        return httpContext;
    }

    public static CashfreeWebhookController CreateUnifiedWebhookController(IServiceProvider sp)
        => new(
            sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<CmsSubscriptionWebhookProcessor>(),
            sp.GetRequiredService<HospitalPaymentWebhookService>(),
            sp.GetRequiredService<HospitalPaymentLinkService>(),
            sp.GetRequiredService<ILogger<CashfreeWebhookController>>(),
            sp.GetRequiredService<IHostEnvironment>());

    public static CmsSubscriptionWebhookController CreateCmsWebhookController(IServiceProvider sp)
        => new(sp.GetRequiredService<CmsSubscriptionWebhookProcessor>());

    public static HospitalPaymentsController CreateHospitalPaymentsController(
        IServiceProvider sp,
        ClaimsPrincipal? user = null)
    {
        var controller = new HospitalPaymentsController(
            sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<HospitalCashfreeGatewayService>(),
            sp.GetRequiredService<HospitalPaymentOrderService>(),
            sp.GetRequiredService<HospitalPaymentAllocationService>(),
            sp.GetRequiredService<ILogger<HospitalPaymentsController>>());
        if (user != null)
        {
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user }
            };
        }
        return controller;
    }

    public static HospitalPaymentQrsController CreateHospitalPaymentQrsController(
        IServiceProvider sp,
        ClaimsPrincipal? user = null)
    {
        var controller = new HospitalPaymentQrsController(
            sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<PaymentMerchantRouter>(),
            sp.GetRequiredService<HospitalPaymentOrderService>());
        if (user != null)
        {
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user }
            };
        }
        return controller;
    }

    public static BillingController CreateBillingController(IServiceProvider sp, ClaimsPrincipal user)
        => new(
            sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<ILogger<BillingController>>(),
            sp.GetRequiredService<IConfiguration>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user }
            }
        };

    public static CmsSubscriptionCashfreeController CreateCmsCashfreeController(
        IServiceProvider sp,
        ClaimsPrincipal user)
        => new(
            sp.GetRequiredService<AppDbContext>(),
            sp.GetRequiredService<CmsSubscriptionCashfreeService>(),
            sp.GetRequiredService<ILogger<CmsSubscriptionCashfreeController>>(),
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IHostEnvironment>())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user }
            }
        };

    public static ClaimsPrincipal MakeUser(int userId, string role, int hospitalId, int? branchId = null, string email = "staff@pulseleef.com")
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(ClaimTypes.Role, role),
            new("HospitalId", hospitalId.ToString()),
            new(ClaimTypes.Email, email),
            new(ClaimTypes.Name, "Test User")
        };
        if (branchId.HasValue)
            claims.Add(new("BranchId", branchId.Value.ToString()));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth"));
    }

    public static int StatusCodeOf(IActionResult result)
        => result switch
        {
            ObjectResult obj => obj.StatusCode ?? 200,
            StatusCodeResult sc => sc.StatusCode,
            _ => 200
        };

    public static JsonElement JsonBodyOf(IActionResult result)
    {
        var value = result switch
        {
            ObjectResult obj => obj.Value,
            JsonResult jr => jr.Value,
            _ => new { }
        };
        return JsonDocument.Parse(JsonSerializer.Serialize(value ?? new { })).RootElement.Clone();
    }

    public (CashfreeMerchantCredential CmsCred, CashfreeMerchantCredential HospitalCred) SeedSharedCredentials(
        AppDbContext db,
        int hospitalId,
        string appId = "CF_APP_SHARED_01",
        string secretKey = "cfsk_shared_test_secret_1234567890",
        string? modeOverride = null)
    {
        var mode = modeOverride ?? Mode;
        var encApp = CredentialStore.Encrypt(appId);
        var encSec = CredentialStore.Encrypt(secretKey);

        db.CmsOwnerMerchantSettings.Add(new CmsOwnerMerchantSetting
        {
            Provider = CmsOwnerMerchantSetting.ProviderCashfree,
            MerchantName = "CMS Owner",
            Mode = mode,
            IsEnabled = true,
            IsCredentialVerified = true,
            KycStatus = CmsOwnerMerchantSetting.KycApproved
        });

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

        var cmsCred = new CashfreeMerchantCredential
        {
            Provider = CashfreeMerchantCredential.ProviderCashfree,
            MerchantType = CashfreeMerchantCredential.MerchantTypeCms,
            HospitalId = null,
            Mode = mode,
            EncryptedAppId = encApp,
            EncryptedSecretKey = encSec,
            Version = 1,
            IsActive = true,
            IsVerified = true,
            CreatedAt = DateTime.UtcNow
        };

        var hospitalCred = new CashfreeMerchantCredential
        {
            Provider = CashfreeMerchantCredential.ProviderCashfree,
            MerchantType = CashfreeMerchantCredential.MerchantTypeHospital,
            HospitalId = hospitalId,
            Mode = mode,
            EncryptedAppId = encApp,
            EncryptedSecretKey = encSec,
            Version = 1,
            IsActive = true,
            IsVerified = true,
            CreatedAt = DateTime.UtcNow
        };

        db.CashfreeMerchantCredentials.AddRange(cmsCred, hospitalCred);
        db.SaveChanges();
        return (cmsCred, hospitalCred);
    }

    public (Hospital Hospital, Branch Branch, Patient Patient, Doctor Doctor, Appointment Appointment, Billing Bill)
        SeedHospitalInvoice(AppDbContext db, string suffix = "1", decimal amount = 100m, string billingType = "OP")
    {
        var hospital = new Hospital
        {
            Name = $"Hospital {suffix}",
            Phone = "9876543210",
            Email = $"hosp{suffix}@pulseleef.com",
            IsActive = true
        };
        db.Hospitals.Add(hospital);
        db.SaveChanges();

        var branch = new Branch
        {
            HospitalId = hospital.Id,
            Name = $"Branch {suffix}",
            Phone = "9876543211",
            IsActive = true
        };
        db.Branches.Add(branch);
        db.SaveChanges();

        var patient = new Patient
        {
            PatientCode = $"P-{suffix}-{Guid.NewGuid():N}"[..16],
            Name = $"Patient {suffix}",
            Phone = "9998887776",
            Age = 32,
            Gender = "Male",
            Email = $"patient{suffix}@gmail.com",
            HospitalId = hospital.Id
        };
        db.Patients.Add(patient);

        var doctor = new Doctor
        {
            Name = $"Dr {suffix}",
            HospitalId = hospital.Id,
            BranchId = branch.Id,
            Fees = amount,
            IsActive = true
        };
        db.Doctors.Add(doctor);
        db.SaveChanges();

        var appt = new Appointment
        {
            DoctorId = doctor.Id,
            PatientId = patient.Id,
            HospitalId = hospital.Id,
            BranchId = branch.Id,
            Date = DateTime.UtcNow.Date,
            StartTime = TimeSpan.FromHours(10),
            TokenNumber = $"TKN{suffix}",
            ConsultationFee = amount,
            PaymentStatus = "Pending"
        };
        db.Appointments.Add(appt);
        db.SaveChanges();

        var bill = new Billing
        {
            InvoiceNumber = $"BILL-{suffix}-{Random.Shared.Next(1000, 9999)}",
            BillingType = billingType,
            AppointmentId = appt.Id,
            PatientId = patient.Id,
            DoctorId = doctor.Id,
            HospitalId = hospital.Id,
            BranchId = branch.Id,
            SubTotal = amount,
            TotalAmount = amount,
            Status = "Pending",
            CreatedAt = DateTime.UtcNow
        };
        db.Billings.Add(bill);
        db.SaveChanges();

        return (hospital, branch, patient, doctor, appt, bill);
    }

    public void Dispose()
    {
        Services.Dispose();
        _keeperConnection.Dispose();
        SqliteConnection.ClearAllPools();
        foreach (var path in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
        {
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Ignore transient file locks during teardown.
            }
        }
    }
}
