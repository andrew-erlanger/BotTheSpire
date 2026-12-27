using BotTheSpire.Brain;
using BotTheSpire.Driver;
using BotTheSpire.Net;
using BotTheSpire.PureCs;
using BotTheSpire.Voice;
using Xunit;

namespace BotTheSpire.Tests;

public sealed class PureModLogicTests
{
    // --- BotSoul ---

    [Fact]
    public void BotSoul_HasExact26UniqueShortQuirks()
    {
        Assert.Equal(26, BotSoul.SpireQuirks.Length);
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string q in BotSoul.SpireQuirks)
        {
            Assert.False(string.IsNullOrWhiteSpace(q));
            Assert.True(unique.Add(q), $"Duplicate quirk: {q}");
            int wordCount = q.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            Assert.InRange(wordCount, 1, BotSoul.MaxQuirkWords);
        }
    }

    [Theory]
    [InlineData("HypeMan", "O:high C:low E:high A:high N:med")]
    [InlineData("Tryhard", "O:low C:high E:med A:low N:high")]
    [InlineData("Gremlin", "O:high C:low E:high A:low N:med")]
    [InlineData("Stoic", "O:low C:high E:low A:med N:low")]
    [InlineData("Grandmaster", "O:high C:high E:low A:med N:low")]
    [InlineData("Balanced", "O:med C:med E:med A:med N:low")]
    [InlineData("unknown_preset", "O:med C:med E:med A:med N:low")]
    public void BotSoul_CanonicalOceanForPersonality_MatchesSchema(string preset, string expected)
    {
        Assert.Equal(expected, BotSoul.CanonicalOceanForPersonality(preset));
    }

    [Fact]
    public void BotSoul_NormalizeOcean_CanonicalizesOrderCaseAndFallsBackWhenIncomplete()
    {
        string normalized = BotSoul.NormalizeOcean("n:HIGH a:medium e:LOW c:Med o:high");
        Assert.Equal("O:high C:med E:low A:med N:high", normalized);

        // Missing trait N -> falls back to preset canonical OCEAN
        string fallback = BotSoul.NormalizeOcean("O:high C:low E:med A:low", fallbackPersonality: "Tryhard");
        Assert.Equal(BotSoul.CanonicalOceanForPersonality("Tryhard"), fallback);

        // Random generation always produces valid normalized OCEAN
        var rng = new Random(12345);
        for (int i = 0; i < 20; i++)
        {
            string rand = BotSoul.GenerateRandomOcean(rng);
            Assert.Equal(rand, BotSoul.NormalizeOcean(rand));
        }
    }

    [Fact]
    public void BotSoul_QuirkSelectionAndSanitization_AreBoundedAndDeterministic()
    {
        string q0 = BotSoul.PickDeterministicQuirk(0);
        string q1 = BotSoul.PickDeterministicQuirk(1);
        string q2 = BotSoul.PickDeterministicQuirk(2);
        Assert.Equal(q0, BotSoul.PickDeterministicQuirk(0));
        Assert.NotEqual(q0, q1);
        Assert.NotEqual(q1, q2);
        Assert.Contains(BotSoul.PickDeterministicQuirk(-5), BotSoul.SpireQuirks);
        Assert.Contains(BotSoul.PickDeterministicQuirk(99), BotSoul.SpireQuirks);

        var rng = new Random(7);
        var avoid = new[] { q0, q1 };
        for (int i = 0; i < 20; i++)
        {
            string picked = BotSoul.PickRandomQuirk(rng, excludeQuirk: q2, avoidQuirks: avoid);
            Assert.NotEqual(q0, picked);
            Assert.NotEqual(q1, picked);
            Assert.NotEqual(q2, picked);
        }

        // Trims overly long quirks to MaxQuirkWords (8)
        string longQuirk = "one two three four five six seven eight nine ten eleven";
        Assert.Equal("one two three four five six seven eight", BotSoul.SanitizeQuirk(longQuirk));
        Assert.Equal("", BotSoul.SanitizeQuirk("   "));
    }

    [Fact]
    public void BotSoul_PersonalityChaos_ClampsCyclesAndScalesMonotonically()
    {
        Assert.Equal(BotSoul.ChaosOff, BotSoul.NormalizePersonalityChaos(-99));
        Assert.Equal(BotSoul.ChaosFullGremlin, BotSoul.NormalizePersonalityChaos(99));

        Assert.Equal(1, BotSoul.NextPersonalityChaos(0));
        Assert.Equal(2, BotSoul.NextPersonalityChaos(1));
        Assert.Equal(3, BotSoul.NextPersonalityChaos(2));
        Assert.Equal(0, BotSoul.NextPersonalityChaos(3));

        float prevBias = -1f;
        float prevTemp = -1f;
        for (int lvl = 0; lvl <= 3; lvl++)
        {
            float b = BotSoul.GetChaosBiasScale(lvl);
            float t = BotSoul.GetChaosTemperatureScale(lvl);
            Assert.True(b > prevBias);
            Assert.True(t > prevTemp);
            Assert.False(string.IsNullOrWhiteSpace(BotSoul.FormatPersonalityChaosLabel(lvl)));
            prevBias = b;
            prevTemp = t;
        }
    }

    // --- BotNameGenerator ---

    [Fact]
    public void BotNameGenerator_PoolIsCleanAndPickRandomRespectsExclusions()
    {
        Assert.True(BotNameGenerator.Pool.Count >= 50);
        foreach (string name in BotNameGenerator.Pool)
        {
            Assert.InRange(name.Length, 1, BotNameGenerator.MaxNameLength);
            Assert.Equal(name, BotNameGenerator.Sanitize(name));
        }

        // Exclude everything except one name
        string onlyAllowed = BotNameGenerator.Pool[0];
        var exclude = BotNameGenerator.Pool.Skip(1).ToList();
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(onlyAllowed, BotNameGenerator.PickRandom(exclude));
        }

        // Exclude ALL names -> still returns a valid fallback from pool without throwing
        string fallback = BotNameGenerator.PickRandom(BotNameGenerator.Pool.ToList());
        Assert.Contains(fallback, BotNameGenerator.Pool);
    }

    [Theory]
    [InlineData("[color=red]Claw[/color]", "color=redClaw/color")]
    [InlineData("  Iron\n\t\0Clad  ", "IronClad")]
    [InlineData("VeryLongSupercalifragilisticName", "VeryLongSupercalifra")]
    [InlineData("   [\n\t]  ", "")]
    [InlineData(null, "")]
    public void BotNameGenerator_Sanitize_StripsBbCodeControlCharsAndCapsLength(string? raw, string expected)
    {
        string cleaned = BotNameGenerator.Sanitize(raw);
        Assert.Equal(expected, cleaned);
        Assert.True(cleaned.Length <= BotNameGenerator.MaxNameLength);
        Assert.DoesNotContain("[", cleaned);
        Assert.DoesNotContain("]", cleaned);
    }

    // --- BotRelationshipTracker ---

    [Fact]
    public void BotRelationshipTracker_TracksDynamicsClampingAndPerCombatDedup()
    {
        var tracker = new BotRelationshipTracker();

        // Self / invalid pairs are ignored
        Assert.Equal(0, tracker.Adjust(1, 1, +5));
        Assert.Equal(0, tracker.Adjust(-1, 2, +5));
        Assert.Equal(0, tracker.Adjust(0, 99, +5));

        // Mend creates asymmetric Bromance (+2 receiver->healer, +1 healer->receiver)
        tracker.RecordMend(healerSeat: 1, targetSeat: 0);
        Assert.Equal(2, tracker.GetScore(0, 1));
        Assert.Equal(1, tracker.GetScore(1, 0));
        Assert.Equal(RelationshipDynamic.Bromance, tracker.GetDynamic(0, 1));
        Assert.Equal(RelationshipDynamic.Neutral, tracker.GetDynamic(1, 0));

        // Clamping upper bound +5
        tracker.Adjust(0, 1, +100);
        Assert.Equal(BotRelationshipTracker.MaxScore, tracker.GetScore(0, 1));

        // Catastrophic blunder drives teammates into Rivalry (<= -2)
        tracker.RecordBlunder(blunderSeat: 2, pwinDelta: -0.22f, seatCount: 4);
        Assert.Equal(-2, tracker.GetScore(0, 2));
        Assert.Equal(-2, tracker.GetScore(1, 2));
        Assert.Equal(-2, tracker.GetScore(3, 2));
        Assert.Equal(RelationshipDynamic.Rivalry, tracker.GetDynamic(1, 2));

        // Non-finite or mild delta ignored
        tracker.RecordBlunder(blunderSeat: 2, pwinDelta: float.NaN, seatCount: 4);
        tracker.RecordBlunder(blunderSeat: 2, pwinDelta: -0.02f, seatCount: 4);
        Assert.Equal(-2, tracker.GetScore(1, 2));

        // Greedy potion dedups once per combat until ResetCombat()
        tracker.RecordGreedyPotionDamage(victimSeat: 2, seatCount: 4);
        tracker.RecordGreedyPotionDamage(victimSeat: 2, seatCount: 4);
        Assert.Equal(-3, tracker.GetScore(1, 2));
        tracker.ResetCombat();
        tracker.RecordGreedyPotionDamage(victimSeat: 2, seatCount: 4);
        Assert.Equal(-4, tracker.GetScore(1, 2));

        // Treasure clash dedups once per room until OnRoomChanged()
        tracker.RecordTreasureClash(1, 3, penalty: -1);
        tracker.RecordTreasureClash(3, 1, penalty: -1);
        Assert.Equal(-1, tracker.GetScore(1, 3));
        Assert.Equal(-1, tracker.GetScore(3, 1));
        tracker.OnRoomChanged();
        tracker.RecordTreasureClash(1, 3, penalty: -1);
        Assert.Equal(-2, tracker.GetScore(1, 3));

        // PickMostOpinionatedSpeaker picks rival vs bromance seat accurately
        tracker.ResetRun();
        tracker.Adjust(1, 0, +4);
        tracker.Adjust(2, 0, -4);
        tracker.Adjust(3, 0, 0);
        Assert.Equal(2, tracker.PickMostOpinionatedSpeaker(new[] { 1, 2, 3 }, subjectSeat: 0, preferRival: true));
        Assert.Equal(1, tracker.PickMostOpinionatedSpeaker(new[] { 1, 2, 3 }, subjectSeat: 0, preferRival: false));
    }

    // --- MapCanvasEvent (ISpireVoice.cs) ---

    [Fact]
    public void MapCanvasEvent_FormatsSchemaStringsAndClampsBounds()
    {
        Assert.Equal(
            "HUMAN_DEFACED_BOT_DOODLE(target=S2, bot_art=coffee_cup, style=X_SCRIBBLE, overlap=100%)",
            MapCanvasEvent.DefacedBotDoodle(2, "Coffee Cup", "x_scribble", 150));

        Assert.Equal(
            "HUMAN_ADDED_TO_BOT_DOODLE(target=S1, bot_art=duck, position=beside)",
            MapCanvasEvent.AddedToBotDoodle(1, "duck", "invalid_pos"));

        Assert.Equal(
            "HUMAN_DREW_MARGIN(art=star(0.87), strokes=3)",
            MapCanvasEvent.DrewMargin("Star", 0.874f, 3));

        Assert.Equal(
            "HUMAN_DREW_MARGIN(art=abstract(0.00), strokes=1)",
            MapCanvasEvent.DrewMargin("  ", float.NaN, 0));

        Assert.Equal(
            "HUMAN_DREW_NEAR_NODE(art=skull(1.00), node=F14_ELITE_ROOM)",
            MapCanvasEvent.DrewNearNode("skull", 1.5f, 14, "elite room"));
    }

    // --- QuickDrawLibrary + SketchClassifier integration ---

    [Fact]
    public void QuickDrawLibrary_All20ClassesMatchWhitelistAndUnpackValidStrokes()
    {
        string[] expectedClasses =
        {
            "skull", "campfire", "diamond", "crown", "coffee cup",
            "moon", "sword", "lightning", "eye", "star",
            "cat", "duck", "bat", "dragon", "mushroom",
            "smiley face", "octopus", "penguin", "fish", "sun",
        };

        foreach (string cls in expectedClasses)
        {
            Assert.True(QuickDrawLibrary.HasClass(cls), $"Missing QuickDraw class: {cls}");
            Assert.True(SpireGptTextSanitizer.IsKnownDoodleKind(cls, out _), $"Sanitizer rejected QuickDraw class: {cls}");

            int variants = QuickDrawLibrary.GetVariantCount(cls);
            Assert.True(variants >= 2, $"Expected >=2 variants for {cls}, got {variants}");

            for (int v = 0; v < variants; v++)
            {
                var strokes = QuickDrawLibrary.GetNormalizedStrokes(cls, v);
                Assert.NotEmpty(strokes);
                foreach (var st in strokes)
                {
                    Assert.True(st.Count >= 2);
                    foreach (var pt in st)
                    {
                        Assert.InRange(pt.X, -0.65f, 0.65f);
                        Assert.InRange(pt.Y, -0.65f, 0.65f);
                    }
                }
            }
        }

        // Every IdleMarginaliaPool item must exist in QuickDrawLibrary
        foreach (string idle in QuickDrawLibrary.IdleMarginaliaPool)
        {
            Assert.True(QuickDrawLibrary.HasClass(idle), $"IdleMarginaliaPool entry missing: {idle}");
        }

        // Smoke-check embedded SketchClassifier on real QuickDraw vector drawings
        var clf = SketchClassifier.LoadEmbedded();
        Assert.NotNull(clf);
        foreach (string sample in new[] { "skull", "star", "duck" })
        {
            var rawStrokes = QuickDrawLibrary.GetNormalizedStrokes(sample, 0);
            var tuples = rawStrokes.Select(s => (IReadOnlyList<(float X, float Y)>)s.Select(p => (p.X, p.Y)).ToArray()).ToArray();
            var pred = clf!.Classify(tuples, returnLogits: true);
            Assert.True(pred.IsValid);
            Assert.True(float.IsFinite(pred.Top1Prob));
            Assert.InRange(pred.Top1Prob, 0f, 1f);
        }
    }
}
