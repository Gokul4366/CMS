
using System;
using System.Collections.Concurrent;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AuthDemo.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using MySqlConnector;

namespace AuthDemo.Services;

/// <summary>
/// Provides a MySQL session-scoped named advisory lock paired with an EF Core
/// database transaction for a hospital payment recovery operation.
///
/// The lock is released only after the transaction commits or rolls back, or
/// when the handle is disposed.
/// </summary>
public sealed class HospitalPaymentRecoveryLockService
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> NonMySqlLocks = new(StringComparer.Ordinal);
    private readonly AppDbContext _db;

    public HospitalPaymentRecoveryLockService(AppDbContext db)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
    }

    public async Task<PaymentRecoveryLockHandle?> TryAcquireAsync(
        int hospitalId,
        string gatewayPaymentId,
        CancellationToken cancellationToken = default)
    {
        if (hospitalId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(hospitalId));
        }

        if (string.IsNullOrWhiteSpace(gatewayPaymentId))
        {
            throw new ArgumentException(
                "Gateway payment ID is required.",
                nameof(gatewayPaymentId));
        }

        gatewayPaymentId = gatewayPaymentId.Trim();

        if (gatewayPaymentId.Length > 150)
        {
            throw new ArgumentException(
                "Gateway payment ID cannot exceed 150 characters.",
                nameof(gatewayPaymentId));
        }

        // Avoid opening a nested transaction.
        if (_db.Database.CurrentTransaction != null)
        {
            throw new InvalidOperationException(
                "A database transaction is already active. " +
                "Acquire the payment recovery lock before " +
                "starting another transaction.");
        }

        var connectionString = _db.Database.GetConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                "MySQL connection string is missing.");
        }

        // Hash the payment ID into a bounded (<= 64 char) MySQL lock name.
        var resource = CreateLockResource(
            hospitalId,
            gatewayPaymentId);

        if (!_db.Database.IsMySql())
        {
            if (!string.Equals(_db.Database.ProviderName, "Microsoft.EntityFrameworkCore.Sqlite", StringComparison.Ordinal))
                throw new InvalidOperationException("Unsupported database provider for payment recovery locking.");

            var semKey = $"{connectionString}::{resource}";
            var semaphore = NonMySqlLocks.GetOrAdd(semKey, _ => new SemaphoreSlim(1, 1));
            if (!await semaphore.WaitAsync(0, cancellationToken).ConfigureAwait(false))
                return null;

            try
            {
                var nonMySqlTx = await _db.Database
                    .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken)
                    .ConfigureAwait(false);
                return new PaymentRecoveryLockHandle(nonMySqlTx, semaphore);
            }
            catch
            {
                semaphore.Release();
                throw;
            }
        }

        var lockConnection = new MySqlConnection(connectionString);
        bool acquired = false;
        IDbContextTransaction? transaction = null;

        try
        {
            await lockConnection.OpenAsync(cancellationToken)
                .ConfigureAwait(false);

            acquired = await MySqlAdvisoryLockHelper.TryAcquireAsync(
                lockConnection,
                resource,
                timeoutSeconds: 0,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!acquired)
            {
                await lockConnection.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            transaction = await _db.Database
                .BeginTransactionAsync(
                    IsolationLevel.Serializable,
                    cancellationToken).ConfigureAwait(false);

            return new PaymentRecoveryLockHandle(
                transaction,
                lockConnection,
                resource);
        }
        catch
        {
            if (transaction != null)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None)
                        .ConfigureAwait(false);
                }
                finally
                {
                    await transaction.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (acquired)
            {
                await ReleaseOrClearPoolAsync(lockConnection, resource)
                    .ConfigureAwait(false);
            }

            await lockConnection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static string CreateLockResource(
        int hospitalId,
        string gatewayPaymentId)
    {
        var bytes = SHA256.HashData(
            Encoding.UTF8.GetBytes(gatewayPaymentId));

        var hash = Convert.ToHexString(bytes);

        return MySqlAdvisoryLockHelper.NormalizeLockName(
            $"hpr:v1:{hospitalId}:{hash[..40]}");
    }

    internal static async Task ReleaseOrClearPoolAsync(
        MySqlConnection connection,
        string resource)
    {
        try
        {
            if (connection.State == ConnectionState.Open &&
                await MySqlAdvisoryLockHelper.TryReleaseAsync(connection, resource)
                    .ConfigureAwait(false))
            {
                return;
            }
        }
        catch
        {
            // Fall through to clearing the pooled connection.
        }

        await MySqlAdvisoryLockHelper.ClearPoolIfMySqlAsync(connection)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// Owns a database transaction and its MySQL named advisory lock.
/// Disposing without committing rolls the transaction back before releasing the lock.
/// </summary>
public sealed class PaymentRecoveryLockHandle : IAsyncDisposable
{
    private readonly IDbContextTransaction _transaction;
    private readonly MySqlConnection? _lockConnection;
    private readonly string? _resource;
    private readonly SemaphoreSlim? _nonMySqlSemaphore;

    private bool _completed;
    private bool _lockReleased;
    private bool _disposed;

    internal PaymentRecoveryLockHandle(
        IDbContextTransaction transaction,
        MySqlConnection lockConnection,
        string resource)
    {
        _transaction = transaction;
        _lockConnection = lockConnection;
        _resource = resource;
    }

    internal PaymentRecoveryLockHandle(
        IDbContextTransaction transaction,
        SemaphoreSlim nonMySqlSemaphore)
    {
        _transaction = transaction;
        _nonMySqlSemaphore = nonMySqlSemaphore;
    }

    public async Task CommitAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_completed)
        {
            throw new InvalidOperationException(
                "Transaction has already been completed.");
        }

        if (_lockConnection != null && _lockConnection.State != ConnectionState.Open)
        {
            throw new InvalidOperationException(
                "The MySQL payment recovery lock connection was lost before commit.");
        }

        await _transaction.CommitAsync(
            cancellationToken).ConfigureAwait(false);

        _completed = true;
        await ReleaseLockAsync().ConfigureAwait(false);
    }

    public async Task RollbackAsync(
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (_completed)
        {
            throw new InvalidOperationException(
                "Transaction has already been completed.");
        }

        await _transaction.RollbackAsync(
            cancellationToken).ConfigureAwait(false);

        _completed = true;
        await ReleaseLockAsync().ConfigureAwait(false);
    }

    private async Task ReleaseLockAsync()
    {
        if (_lockReleased)
            return;

        _lockReleased = true;
        if (_lockConnection != null && !string.IsNullOrEmpty(_resource))
        {
            await HospitalPaymentRecoveryLockService
                .ReleaseOrClearPoolAsync(_lockConnection, _resource)
                .ConfigureAwait(false);
        }
        else if (_nonMySqlSemaphore != null)
        {
            _nonMySqlSemaphore.Release();
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(
                nameof(PaymentRecoveryLockHandle));
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;

        _disposed = true;

        try
        {
            if (!_completed)
            {
                await _transaction.RollbackAsync(
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally
        {
            try
            {
                await ReleaseLockAsync().ConfigureAwait(false);
            }
            finally
            {
                await _transaction.DisposeAsync().ConfigureAwait(false);
                if (_lockConnection != null)
                    await _lockConnection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
