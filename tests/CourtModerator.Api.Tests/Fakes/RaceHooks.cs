using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CourtModerator.Api.Tests.Fakes;

/// <summary>
/// Simulates a concurrent request deterministically: runs a one-shot action just before the first
/// database command whose SQL matches. The action gets that command, so it can write
/// through the same connection and transaction (the shared in-memory SQLite connection allows no other).
/// </summary>
internal sealed class CommandHookInterceptor : DbCommandInterceptor
{
    private Func<string, bool>? _when;
    private Func<DbCommand, Task>? _action;

    public void Arm(string sqlFragment, Func<DbCommand, Task> action) =>
        Arm(sql => sql.Contains(sqlFragment, StringComparison.Ordinal), action);

    public void Arm(Func<string, bool> when, Func<DbCommand, Task> action)
    {
        _when = when;
        _action = action;
    }

    public bool Fired { get; private set; }

    private async Task RunAsync(DbCommand command)
    {
        if (_action is null || _when is null || !_when(command.CommandText))
            return;
        var action = _action;
        _action = null;
        Fired = true;
        await action(command);
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
    {
        await RunAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        await RunAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken ct = default)
    {
        await RunAsync(command);
        return result;
    }
}

/// <summary>
/// Runs a one-shot action at the start of the first SaveChanges whose context matches a predicate,
/// before EF opens its transaction: a write made there is committed, as a racing request's would be.
/// </summary>
internal sealed class SavingHookInterceptor : SaveChangesInterceptor
{
    private Func<DbContext, bool>? _when;
    private Func<DbContext, Task>? _action;

    public void Arm(Func<DbContext, bool> when, Func<DbContext, Task> action)
    {
        _when = when;
        _action = action;
    }

    public bool Fired { get; private set; }

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (_action is not null && eventData.Context is { } context && _when!(context))
        {
            var action = _action;
            _action = null;
            Fired = true;
            await action(context);
        }
        return result;
    }
}
