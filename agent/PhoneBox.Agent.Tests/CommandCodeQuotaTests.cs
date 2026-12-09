using System.Globalization;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Command Code's account summary, as the app writes it to %APPDATA%\Command Code\app-state.json. These tests never
/// read that file and never touch the network.
/// </summary>
public sealed class CommandCodeQuotaTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("phonebox-commandcode-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    // The shape of the app's state, with the numbers of a real account.
    private const string State = """
        {
          "accountCache": {
            "fetchedAt": 1796664020944,
            "result": {
              "overview": {
                "credits": { "monthlyCredits": 59.5120698354 },
                "subscription": { "planId": "individual-goat", "status": "active",
                                   "currentPeriodStart": "2026-11-23T12:30:28Z", "currentPeriodEnd": "2026-12-23T12:30:28Z" },
                "windowLimits": {
                  "limited": true,
                  "fiveHour": { "used": 0.2331424788, "cap": 14, "exceeded": false, "resetAt": 1796508097866 },
                  "weekly": { "used": 2.833404588, "cap": 35, "exceeded": false, "resetAt": 1796664020944 }
                }
              }
            }
          }
        }
        """;

    [Fact]
    public void TheWindowsAreTheShareOfTheCreditsUsed()
    {
        var reading = CommandCodeQuota.Parse(State);
        Assert.NotNull(reading);
        Assert.Collection(reading.Value.Limits,
            five =>
            {
                Assert.Equal("5-hour", five.Label);
                Assert.Equal(0.2331424788 / 14 * 100, five.Percent, 6);
                Assert.Equal(1796508097866, five.ResetsAt);
                Assert.Equal(5 * 3600L, five.WindowSec);
                Assert.Equal("normal", five.Severity);
            },
            weekly =>
            {
                Assert.Equal("Weekly", weekly.Label);
                Assert.Equal(2.833404588 / 35 * 100, weekly.Percent, 6);
                Assert.Equal(1796664020944, weekly.ResetsAt);
                Assert.Equal(7 * 86400L, weekly.WindowSec);
            });
    }

    [Fact]
    public void TheCreditsThePlanAndTheEndOfThePeriodComeAlong()
    {
        var reading = CommandCodeQuota.Parse(State);
        Assert.NotNull(reading);
        Assert.Equal("Individual Goat", reading.Value.Plan);
        var end = DateTimeOffset.Parse("2026-12-23T12:30:28Z", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert.Equal("59.51 credits left · until " + end.ToLocalTime().ToString("d MMM", CultureInfo.InvariantCulture),
            reading.Value.Extra);
        Assert.Equal(1796664020944, reading.Value.FetchedAt);
    }

    [Fact]
    public void AWindowWithoutACapHasNoPercentageAndIsNotZero()
    {
        var reading = CommandCodeQuota.Parse("""
            {"accountCache":{"result":{"overview":{"windowLimits":{"fiveHour":{"used":3}},"credits":{"monthlyCredits":12}}}}}
            """);
        Assert.NotNull(reading);
        // without a cap there is no percentage, and that is "no data", not zero
        Assert.Empty(reading.Value.Limits);
        Assert.Equal("12 credits left", reading.Value.Extra);
    }

    [Fact]
    public void AStateWithoutAnOverviewIsNoReading()
    {
        Assert.Null(CommandCodeQuota.Parse("{}"));
        Assert.Null(CommandCodeQuota.Parse("not json"));
    }

    [Fact]
    public void ThePlanNameComesFromThePlanId()
    {
        Assert.Equal("Individual Goat", CommandCodeQuota.PlanName("individual-goat"));
        Assert.Equal("Pro", CommandCodeQuota.PlanName("pro"));
        Assert.Null(CommandCodeQuota.PlanName("  "));
        Assert.Null(CommandCodeQuota.PlanName(null));
    }

    [Fact]
    public async Task TheAgentReadsTheFileTheAppWrote()
    {
        var path = Path.Combine(_root, "app-state.json");
        await File.WriteAllTextAsync(path, State);
        var agent = new QuotaMonitor(new ListLogger<QuotaMonitor>()) { CommandCodeStatePath = path };

        await agent.CommandCodeTickAsync(1796664020944, CancellationToken.None);

        var provider = Assert.Single(agent.Snapshot().Where(p => p.Id == "commandcode"));
        Assert.Equal("Command Code", provider.Name);
        Assert.Equal("Individual Goat", provider.Plan);
        Assert.Equal(2, provider.Limits.Count);
        Assert.Equal(1796664020944, provider.UpdatedAt); // the app's own fetch time
        Assert.Null(provider.Error);
    }

    [Fact]
    public async Task WithoutTheFileTheCardSaysSo()
    {
        var agent = new QuotaMonitor(new ListLogger<QuotaMonitor>())
        {
            CommandCodeStatePath = Path.Combine(_root, "missing.json"),
        };

        await agent.CommandCodeTickAsync(1796664020944, CancellationToken.None);

        var provider = Assert.Single(agent.Snapshot().Where(p => p.Id == "commandcode"));
        Assert.NotNull(provider.Error);
        Assert.Empty(provider.Limits);
    }
}
