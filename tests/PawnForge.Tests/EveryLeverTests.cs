namespace PawnForge.Tests;

using System.Collections.Generic;
using System.IO;
using System.Linq;
using PawnForge.UCI;
using Xunit;

/// <summary>
/// One effect test for EVERY hidden research lever of the catalog (not a sample): each lever is
/// set to a value that differs from its default, a fixed-depth <c>bench</c> runs, and the node
/// total must differ from the bare engine's. A lever whose value never reaches the search
/// leaves the total unchanged and fails.
///
/// The levers are discovered from the orchestrator's catalog by reflection, so a lever added
/// later is covered at once and cannot ship unwired. A lever that cannot move a bench by its
/// nature is listed in <see cref="Exempt"/> with the reason, so every exemption is a decision
/// that can be read and challenged.
/// </summary>
public class EveryLeverTests
{
    /// <summary>Depth 10 over the four fixed bench positions with one thread.</summary>
    private const int BenchDepth = 10;

    /// <summary>Levers that cannot move a fixed-depth bench, with the reason.</summary>
    private static readonly Dictionary<string, string> Exempt = new()
    {
        ["UseStableTimeManagement"] = "acts on the clock only; a fixed-depth bench never consults it (covered by TimeManagerTests)",
        ["UseClockImbalance"] = "time management only; a fixed-depth bench never consults the clock",
        ["ClockImbalanceAheadScale"] = "time management only (inert while UseClockImbalance is off, and clock-only when on)",
        ["ClockImbalanceBehindScale"] = "time management only (inert while UseClockImbalance is off, and clock-only when on)",
        ["UseEvalCache"] = "a pure speed lever: it caches the same values, so a fixed-depth node total must NOT move (Band2 tests assert that, and that cache hits occur)",
        ["UseCapturesOnlyMovegen"] = "a pure generation shortcut: the move lists the search sees are identical, so the node total must not move",
        ["AspirationMaxCycles"] = "acts only after a repeated aspiration miss inside one iteration; the bench positions never miss twice, so the total is identical at 1 and at 8 (measured)",
        ["UseLmrTermFutile"] = "term (f) of the LMR-v2 set: its margin needs the static evaluation far below alpha, which the stronger reverse futility and razoring remove first; measured identical at bench depth 10 even with UseLmrV2 on",
        ["MaxPathExtensions"] = "a safety valve far beyond the reach of a bench (asserted in AdvertisedSearchOptionTests)",
        ["UseRefHistoryPruning"] = "read only inside the LMR-v2 early block; coupled to UseLmrV2 (asserted in AdvertisedSearchOptionTests)",
        ["UseRefFutilityFormula"] = "read only inside the LMR-v2 early block; coupled to UseLmrV2 (asserted in AdvertisedSearchOptionTests)",
    };

    /// <summary>
    /// Levers that act only while another lever is set: the partner settings are applied with
    /// the lever under test (a lever gated on a switch that ships off would otherwise look dead
    /// although it is wired). Every entry is a documented coupling, not an exemption.
    /// </summary>
    private static readonly Dictionary<string, (string Name, string Value)[]> Partners = BuildPartners();

    private static Dictionary<string, (string Name, string Value)[]> BuildPartners()
    {
        var lmrV2 = new[] { ("UseLmrV2", "true") };
        var seeReach = new[] { ("UseSeeReach", "true") };
        var trio = new[] { ("UseExtensionTrio", "true") };
        var map = new Dictionary<string, (string, string)[]>
        {
            // The LMR-v2 term set is read only on the UseLmrV2 path.
            ["LmrV2NotImprovingWeight"] = lmrV2,
            ["UseLmrTermComplexity"] = lmrV2,
            ["UseLmrTermPvDistance"] = lmrV2,
            ["UseLmrTermFutile"] = lmrV2,
            ["UseLmrTermTtPv"] = lmrV2,
            ["UseLmrTermNotImproving"] = lmrV2,
            ["UseLmrTermCutNode"] = lmrV2,
            ["UseLmrTermHistory"] = lmrV2,
            ["UseLmrTermFailHighCount"] = lmrV2,
            // The SEE-reach thresholds and the TT-extension ceiling are read only when their
            // feature switch is on; the trio sub-switches only inside the trio master.
            ["SeeReachMaxDepth"] = seeReach,
            ["SeeReachQuietMargin"] = seeReach,
            ["SeeReachNoisyMargin"] = seeReach,
            ["SeeReachHistoryDivisor"] = seeReach,
            ["TtExtensionMaxDepth"] = new[] { ("UseTtExtension", "true") },
            ["UseTrioTtShrink"] = trio,
            ["UseTrioAlphaRaise"] = trio,
            // The verified band only exists beyond the direct range: shrink the range so that
            // the band covers the plies a bench reaches.
            ["RfpVerifyBand"] = new[] { ("RfpMaxDepth", "4") },
        };
        return map;
    }

    /// <summary>Arm values chosen by hand where the end of the range farther from the default
    /// leaves the bench's search untouched.</summary>
    private static readonly Dictionary<string, string> ArmOverride = new()
    {
        ["HistPruneMargin"] = "800",   // the pruner must trip more often, not less
        // The reach only RAISES the SEE-pruning ceiling above SeePruningMaxDepth (tuned to 10), so
        // the values 2..10 of this lever can no longer be observed; 12 is.
        ["SeeReachMaxDepth"] = "12",
    };

    private static EngineOrchestrator NewOrchestrator() => new();

    private static IReadOnlyList<UciOption> HiddenLevers()
    {
        var field = typeof(OptionsMap).GetField("_options",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var dict = (System.Collections.IDictionary)field.GetValue(NewOrchestrator().Options)!;
        return dict.Values.Cast<UciOption>().Where(o => o.Hidden).OrderBy(o => o.Name).ToList();
    }

    public static IEnumerable<object[]> LeverNames() => HiddenLevers().Select(o => new object[] { o.Name });

    /// <summary>A value of the lever that differs from its default and lies inside its range:
    /// the opposite of a check, the end of a spin that is farther from the default.</summary>
    private static string ArmValue(UciOption option)
    {
        if (ArmOverride.TryGetValue(option.Name, out string? chosen)) return chosen;
        if (option.Type == "check") return option.DefaultValue == "true" ? "false" : "true";
        int def = int.Parse(option.DefaultValue);
        int min = option.Min ?? def - 1, max = option.Max ?? def + 1;
        return (def - min >= max - def ? min : max).ToString();
    }

    /// <summary>Levers whose effect only appears at nodes deeper than a depth-10 bench reaches.</summary>
    private static readonly Dictionary<string, int> DepthOverride = new() { ["SeeReachMaxDepth"] = 13 };

    private static long BenchNodes(params (string Name, string Value)[] options) => BenchNodes(BenchDepth, options);

    private static long BenchNodes(int depth, params (string Name, string Value)[] options)
    {
        var writer = new StringWriter();
        var orchestrator = NewOrchestrator();
        foreach (var (name, value) in options) orchestrator.SetOption(name, value, writer);
        orchestrator.Bench(depth, 1, writer);
        var match = System.Text.RegularExpressions.Regex.Match(writer.ToString(), @"Total Nodes:\s*([\d\.\,]+)");
        Assert.True(match.Success, "no 'Total Nodes:' line in bench output:\n" + writer);
        return long.Parse(System.Text.RegularExpressions.Regex.Replace(match.Groups[1].Value, @"\D", ""));
    }

    private static readonly Lazy<long> Bare = new(() => BenchNodes());

    [Theory]
    [MemberData(nameof(LeverNames))]
    public void EveryHiddenLever_ChangesTheSearch(string name)
    {
        if (Exempt.TryGetValue(name, out string? reason))
        {
            Assert.False(string.IsNullOrWhiteSpace(reason));
            return;
        }

        var option = HiddenLevers().Single(o => o.Name == name);
        string value = ArmValue(option);
        var settings = new List<(string Name, string Value)>();
        if (Partners.TryGetValue(name, out var partners)) settings.AddRange(partners);
        settings.Add((name, value));
        int depth = DepthOverride.GetValueOrDefault(name, BenchDepth);
        long armed = BenchNodes(depth, settings.ToArray());
        // A coupled lever is judged against the partner alone, not against the bare engine.
        long reference = partners is null && depth == BenchDepth ? Bare.Value : BenchNodes(depth, partners ?? Array.Empty<(string, string)>());
        Assert.True(armed != reference,
            $"{name}={value} left the bench at {armed:N0} nodes, the same as without it: " +
            "the lever is not wired into the search (or needs an exemption with a reason).");
    }

    [Fact]
    public void EveryExemption_NamesARealLever()
    {
        var names = HiddenLevers().Select(o => o.Name).ToHashSet();
        foreach (string exempt in Exempt.Keys)
            Assert.True(names.Contains(exempt), $"exemption '{exempt}' is not a hidden lever of the catalog");
    }
}
