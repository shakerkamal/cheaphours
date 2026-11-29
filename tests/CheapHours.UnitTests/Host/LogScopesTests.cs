using CheapHours.Core.Ids;
using CheapHours.Host.Observability;
using Microsoft.Extensions.Logging;

namespace CheapHours.UnitTests.Host;

/// <summary>
/// Scope values can come from outside (a vendor's device id, a charge point id from the URL). A line break in one is
/// stored as the text <c>\r</c> or <c>\n</c>, so a logger that writes scope values as text cannot be made to start a
/// forged entry (CodeQL <c>cs/log-forging</c>).
/// </summary>
public sealed class LogScopesTests
{
    private static readonly CommandId Command = CommandId.Parse("cmd_1");
    private static readonly DeviceId Device = DeviceId.Parse("dev_1");

    [Fact]
    public void A_line_break_in_an_external_id_is_written_as_text()
    {
        var logger = new ScopeCapturingLogger();

        using (LogScopes.ForDevice(logger, "ocpp", "CP001\r\nwarn: forged"))
        {
        }

        var scope = Assert.Single(logger.Scopes);
        Assert.Equal(@"CP001\r\nwarn: forged", scope[LogScopes.ExternalId]);
    }

    [Fact]
    public void A_line_break_in_a_provider_id_is_written_as_text()
    {
        var logger = new ScopeCapturingLogger();

        using (LogScopes.ForDevice(logger, "ocpp\nx", externalId: null))
        using (LogScopes.ForCommand(logger, Command, Device, "ocpp\rx"))
        {
        }

        Assert.Equal(@"ocpp\nx", logger.Scopes[0][LogScopes.ProviderId]);
        Assert.Equal(@"ocpp\rx", logger.Scopes[1][LogScopes.ProviderId]);
    }

    [Fact]
    public void Ordinary_ids_are_kept_unchanged_so_an_operator_can_search_by_them()
    {
        var logger = new ScopeCapturingLogger();

        using (LogScopes.ForDevice(logger, "carcloud", "veh_42"))
        using (LogScopes.ForCommand(logger, Command, Device, "carcloud"))
        {
        }

        Assert.Equal(
            new Dictionary<string, object?> { [LogScopes.ProviderId] = "carcloud", [LogScopes.ExternalId] = "veh_42" },
            logger.Scopes[0]);
        Assert.Equal(
            new Dictionary<string, object?> { [LogScopes.CommandId] = "cmd_1", [LogScopes.DeviceId] = "dev_1", [LogScopes.ProviderId] = "carcloud" },
            logger.Scopes[1]);
    }

    [Fact]
    public void A_scope_without_a_provider_or_external_id_leaves_the_key_out()
    {
        var logger = new ScopeCapturingLogger();

        using (LogScopes.ForDevice(logger, "heatpumpcloud", externalId: null))
        using (LogScopes.ForCommand(logger, Command, Device, providerId: null))
        {
        }

        Assert.False(logger.Scopes[0].ContainsKey(LogScopes.ExternalId));
        Assert.False(logger.Scopes[1].ContainsKey(LogScopes.ProviderId));
    }

    /// <summary>Keeps the state of every scope opened on it, in order.</summary>
    private sealed class ScopeCapturingLogger : ILogger
    {
        public List<IReadOnlyDictionary<string, object?>> Scopes { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            Scopes.Add(Assert.IsType<IReadOnlyDictionary<string, object?>>(state, exactMatch: false));
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
        }
    }
}
