using AmneziaGeo.Ipc;

using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// The journal keeps a verdict as the English sentence it was rendered to, and the window names it again in the
/// reader's language by reading that sentence back. The two renderings have to stay a pair.
/// </summary>
public sealed class ProbePhraseTests
{
    [Fact]
    public void ProbePreservesTheRuleWithAllSourceLists()
    {
        var rule = new CheckFact("source", "domain:work.example", "proxy", "Work, Shared");
        var report = new ProbeReport(0, "work.example", ProbePaths.Auto, "tunnel by rule", [], ProbeVerdicts.NoRate, ["work.example"])
        {
            RoutingRules = [rule],
        };

        Assert.Equal(rule, Assert.Single(ProbeReport.Parse(report.ToPayload()).RoutingRules));
        Assert.Contains(rule.ToRow(), report.Render());
    }

    [Theory]
    [InlineData("Probe_RouteForecast", "Route forecast for the selected profile")]
    [InlineData("Main_WaitingForRoutingLists", "Waiting for the server’s required routing lists")]
    public void OfflineRoutingVerdictSurvivesTheProbeJournal(string key, string sentence)
    {
        var report = new ProbeReport(0, "work.example", ProbePaths.Auto, string.Empty, [], key, []);

        Assert.EndsWith($"  verdict   {sentence}\n", report.Render());
        var (read, args) = ProbePhrase.Read(sentence);
        Assert.Equal(key, read);
        Assert.Empty(args);
    }

    [Fact]
    public void EveryVerdictReadsBackIntoWhatItWasMadeFrom()
    {
        (string Key, string[] Args)[] cases =
        [
            (ProbeVerdicts.Measured, ["12.3", "4.5", "speed.example"]),
            (ProbeVerdicts.Measured, ["12.3", "4.5"]),
            (ProbeVerdicts.NoRate, ["site.example"]),
            (ProbeVerdicts.Unreachable, ["10.0.0.1"]),
            (ProbeVerdicts.PathUnavailable, ["through"]),
            (ProbeVerdicts.NotConnected, []),
        ];

        foreach (var (key, args) in cases)
        {
            var (read, back) = ProbePhrase.Read(ProbePhrase.English(key, args));

            Assert.Equal(key, read);
            Assert.Equal(args, back);
        }
    }

    [Fact]
    public void ASentenceFromNowhereIsLeftAlone()
    {
        var (key, args) = ProbePhrase.Read("something the journal never wrote");

        Assert.Equal(string.Empty, key);
        Assert.Empty(args);
    }
}
