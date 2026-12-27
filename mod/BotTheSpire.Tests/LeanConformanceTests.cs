using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BotTheSpire.Brain;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.Driver;
using BotTheSpire.Driver.Agency;
using BotTheSpire.FilmRoom;
using BotTheSpire.Protocol;
using BotTheSpire.Tutor;
using BotTheSpire.Ui;
using Xunit;

namespace BotTheSpire.Tests;

/// <summary>
/// AWS Cedar–style Differential Conformance Test Suite.
/// Loads Lean 4 formally verified JSON test vectors from <c>formal/vectors/*.json</c>
/// (generated directly by <c>lake exe emit-vectors</c> from the proved Lean 4 specs in
/// <c>formal/lean/BotTheSpireSpec/</c>) and asserts 100% semantic agreement against the
/// real production C# state machines.
/// </summary>
public sealed class LeanConformanceTests
{
    private static string FindVectorsDir()
    {
        DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "formal", "vectors");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException(
            $"Could not locate formal/vectors/ walking up from {AppContext.BaseDirectory}");
    }

    private static JsonDocument LoadVectors(string fileName)
    {
        string path = Path.Combine(FindVectorsDir(), fileName);
        Assert.True(File.Exists(path), $"Missing Lean conformance vector file: {path}");
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    // -------------------------------------------------------------------------
    // 1. ManualHoldPolicy.cs  <-->  BotTheSpireSpec.ManualHold
    // -------------------------------------------------------------------------

    [Fact]
    public void ManualHold_TickVectors_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("manual_hold_vectors.json");
        JsonElement vectors = doc.RootElement.GetProperty("tickVectors");
        int count = 0;

        foreach (JsonElement vec in vectors.EnumerateArray())
        {
            count++;
            string id = vec.GetProperty("id").GetString()!;
            JsonElement inp = vec.GetProperty("input");
            JsonElement exp = vec.GetProperty("expected");

            bool manualHoldRequested = inp.GetProperty("manualHoldRequested").GetBoolean();
            bool isTelegraph = inp.GetProperty("isTelegraph").GetBoolean();
            bool inCombat = inp.GetProperty("inCombat").GetBoolean();
            bool anyHumanStillActing = inp.GetProperty("anyHumanStillActing").GetBoolean();
            bool humanActedSinceHold = inp.GetProperty("humanActedSinceHold").GetBoolean();
            ulong nowMs = inp.GetProperty("nowMs").GetUInt64();
            ulong holdUntilMs = inp.GetProperty("holdUntilMs").GetUInt64();

            bool actualRelease = ManualHoldPolicy.ShouldReleaseHoldOnTick(
                manualHoldRequested, isTelegraph, inCombat, anyHumanStillActing,
                humanActedSinceHold, nowMs, holdUntilMs);
            bool actualBlock = ManualHoldPolicy.ShouldBlockAllBotCombatActions(
                manualHoldRequested, isTelegraph, inCombat, anyHumanStillActing,
                humanActedSinceHold, nowMs, holdUntilMs);

            Assert.True(
                actualRelease == exp.GetProperty("shouldReleaseHoldOnTick").GetBoolean(),
                $"[{id}] ShouldReleaseHoldOnTick mismatch: actual={actualRelease}");
            Assert.True(
                actualBlock == exp.GetProperty("shouldBlockAllBotCombatActions").GetBoolean(),
                $"[{id}] ShouldBlockAllBotCombatActions mismatch: actual={actualBlock}");
        }

        Assert.True(count >= 10, $"Expected >= 10 ManualHold tick vectors, got {count}");
    }

    [Fact]
    public void ManualHold_TraceVectors_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("manual_hold_vectors.json");
        JsonElement traces = doc.RootElement.GetProperty("traceVectors");
        int count = 0;

        foreach (JsonElement tr in traces.EnumerateArray())
        {
            count++;
            string id = tr.GetProperty("id").GetString()!;
            JsonElement init = tr.GetProperty("initial");
            JsonElement exp = tr.GetProperty("expected");

            bool held = init.GetProperty("held").GetBoolean();
            bool isTelegraph = init.GetProperty("isTelegraph").GetBoolean();
            bool inCombat = init.GetProperty("inCombat").GetBoolean();
            bool anyHumanStillActing = init.GetProperty("anyHumanStillActing").GetBoolean();
            bool humanActedSinceHold = init.GetProperty("humanActedSinceHold").GetBoolean();
            ulong nowMs = init.GetProperty("nowMs").GetUInt64();
            ulong holdUntilMs = init.GetProperty("holdUntilMs").GetUInt64();

            void ApplyPolicy()
            {
                if (ManualHoldPolicy.ShouldReleaseHoldOnTick(
                    held, isTelegraph, inCombat, anyHumanStillActing,
                    humanActedSinceHold, nowMs, holdUntilMs))
                {
                    held = false;
                    isTelegraph = false;
                    holdUntilMs = 0UL;
                }
            }

            foreach (JsonElement ev in tr.GetProperty("events").EnumerateArray())
            {
                string type = ev.GetProperty("type").GetString()!;
                switch (type)
                {
                    case "Wait":
                        if (inCombat && anyHumanStillActing)
                        {
                            held = true;
                            isTelegraph = false;
                            humanActedSinceHold = false;
                            holdUntilMs = 0UL;
                        }
                        else
                        {
                            held = false;
                            isTelegraph = false;
                            humanActedSinceHold = false;
                            holdUntilMs = 0UL;
                        }
                        break;
                    case "StartTelegraph":
                        ulong dur = ev.GetProperty("durationMs").GetUInt64();
                        if (inCombat && anyHumanStillActing)
                        {
                            held = true;
                            isTelegraph = true;
                            humanActedSinceHold = false;
                            holdUntilMs = nowMs + dur;
                        }
                        break;
                    case "Tick":
                        nowMs += ev.GetProperty("dt").GetUInt64();
                        ApplyPolicy();
                        break;
                    case "HumanCardPlay":
                        humanActedSinceHold = true;
                        ApplyPolicy();
                        break;
                    case "Go":
                        held = false;
                        isTelegraph = false;
                        holdUntilMs = 0UL;
                        break;
                    case "EndTurn":
                        anyHumanStillActing = false;
                        ApplyPolicy();
                        break;
                    case "CombatEnd":
                        inCombat = false;
                        ApplyPolicy();
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown ManualHold event type: {type}");
                }
            }

            bool botsAllowed = !ManualHoldPolicy.ShouldBlockAllBotCombatActions(
                held, isTelegraph, inCombat, anyHumanStillActing,
                humanActedSinceHold, nowMs, holdUntilMs);

            Assert.True(held == exp.GetProperty("held").GetBoolean(), $"[{id}] held mismatch");
            Assert.True(botsAllowed == exp.GetProperty("botsAllowed").GetBoolean(), $"[{id}] botsAllowed mismatch");
            Assert.Equal(exp.GetProperty("nowMs").GetUInt64(), nowMs);
        }

        Assert.True(count >= 6, $"Expected >= 6 ManualHold trace vectors, got {count}");
    }

    // -------------------------------------------------------------------------
    // 2. TutorScopeState.cs + TutorBarVisibility.cs  <-->  BotTheSpireSpec.TutorVisibility
    // -------------------------------------------------------------------------

    [Fact]
    public void TutorVisibility_Vectors_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("tutor_visibility_vectors.json");
        JsonElement vectors = doc.RootElement.GetProperty("vectors");
        int count = 0;

        foreach (JsonElement vec in vectors.EnumerateArray())
        {
            count++;
            string id = vec.GetProperty("id").GetString()!;
            var scope = new TutorScopeState();

            foreach (JsonElement act in vec.GetProperty("actions").EnumerateArray())
            {
                string op = act.GetProperty("op").GetString()!;
                switch (op)
                {
                    case "StagePendingDojo":
                        scope.StagePendingDojoTutor();
                        break;
                    case "ClearPendingDojo":
                        scope.ClearPendingDojoTutor();
                        break;
                    case "OnRunStarted":
                        string? runSeed = act.GetProperty("runSeed").ValueKind == JsonValueKind.Null
                            ? null : act.GetProperty("runSeed").GetString();
                        string? persisted = act.GetProperty("persistedDojoSeed").ValueKind == JsonValueKind.Null
                            ? null : act.GetProperty("persistedDojoSeed").GetString();
                        bool isSolo = act.GetProperty("isSoloRun").GetBoolean();
                        scope.OnRunStarted(runSeed, persisted, isSolo);
                        break;
                    case "SetRunOverride":
                        bool? ov = act.GetProperty("value").ValueKind == JsonValueKind.Null
                            ? null : act.GetProperty("value").GetBoolean();
                        scope.SetRunTutorOverride(ov);
                        break;
                    case "MarkActiveInRun":
                        scope.MarkTutorActiveInCurrentRun();
                        break;
                    case "OnRunEnded":
                        scope.OnRunEnded();
                        break;
                    case "OnReturnedToMainMenu":
                        scope.OnReturnedToMainMenu();
                        break;
                    case "OnGlobalSettingChanged":
                        scope.OnGlobalSettingChanged();
                        break;
                    default:
                        throw new InvalidOperationException($"Unknown TutorAction op: {op}");
                }
            }

            JsonElement query = vec.GetProperty("query");
            bool globalTutor = query.GetProperty("globalTutor").GetBoolean();
            bool inRun = query.GetProperty("inRun").GetBoolean();
            bool statusPillVisible = query.GetProperty("statusPillVisible").GetBoolean();

            bool eff = scope.IsEffectivelyEnabled(globalTutor);
            bool pill = TutorBarVisibility.ShouldShowSoloTutorPill(
                inRun, statusPillVisible, eff, scope.WasTutorActiveInCurrentRun);
            string label = TutorBarVisibility.FormatSoloTutorToggleLabel(eff);

            JsonElement exp = vec.GetProperty("expected");
            bool? expOverride = exp.GetProperty("runTutorOverride").ValueKind == JsonValueKind.Null
                ? null : exp.GetProperty("runTutorOverride").GetBoolean();
            string? expSeed = exp.GetProperty("activeDojoSeed").ValueKind == JsonValueKind.Null
                ? null : exp.GetProperty("activeDojoSeed").GetString();

            Assert.True(scope.RunTutorOverride == expOverride, $"[{id}] RunTutorOverride mismatch");
            Assert.True(scope.PendingDojoTutor == exp.GetProperty("pendingDojoTutor").GetBoolean(), $"[{id}] PendingDojoTutor mismatch");
            Assert.True(scope.ActiveDojoSeed == expSeed, $"[{id}] ActiveDojoSeed mismatch: actual='{scope.ActiveDojoSeed}', exp='{expSeed}'");
            Assert.True(scope.WasTutorActiveInCurrentRun == exp.GetProperty("wasTutorActiveInCurrentRun").GetBoolean(), $"[{id}] WasTutorActiveInCurrentRun mismatch");
            Assert.True(eff == exp.GetProperty("isEffectivelyEnabled").GetBoolean(), $"[{id}] IsEffectivelyEnabled mismatch");
            Assert.True(pill == exp.GetProperty("shouldShowSoloTutorPill").GetBoolean(), $"[{id}] ShouldShowSoloTutorPill mismatch");
            Assert.Equal(exp.GetProperty("toggleLabel").GetString(), label);
        }

        Assert.True(count >= 10, $"Expected >= 10 TutorVisibility vectors, got {count}");
    }

    // -------------------------------------------------------------------------
    // 3. RestSiteAfkDecisionGate.cs  <-->  BotTheSpireSpec.RestSiteAfk
    // -------------------------------------------------------------------------

    [Fact]
    public void RestSiteAfk_EvaluateAndHelpers_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("rest_site_afk_vectors.json");

        int evalCount = 0;
        foreach (JsonElement vec in doc.RootElement.GetProperty("evaluateVectors").EnumerateArray())
        {
            evalCount++;
            string id = vec.GetProperty("id").GetString()!;
            JsonElement s = vec.GetProperty("snapshot");
            JsonElement exp = vec.GetProperty("expected");

            var snap = new RestSiteAfkSnapshot
            {
                LocalAlive = s.GetProperty("localAlive").GetBoolean(),
                LocalAlreadyMarkedActed = s.GetProperty("localAlreadyMarkedActed").GetBoolean(),
                LocalRestInFlight = s.GetProperty("localRestInFlight").GetBoolean(),
                RoomUiReady = s.GetProperty("roomUiReady").GetBoolean(),
                ChoicesVisible = s.GetProperty("choicesVisible").GetBoolean(),
                TotalOptionCount = s.GetProperty("totalOptionCount").GetInt32(),
                EnabledOptionCount = s.GetProperty("enabledOptionCount").GetInt32(),
                HasChosenOptionInSync = s.GetProperty("hasChosenOptionInSync").GetBoolean(),
                ProceedButtonEnabled = s.GetProperty("proceedButtonEnabled").GetBoolean(),
                AllAliveAiBotsActed = s.GetProperty("allAliveAiBotsActed").GetBoolean(),
                HasPendingMendTarget = s.GetProperty("hasPendingMendTarget").GetBoolean(),
                IsTargetSelectionOpen = s.GetProperty("isTargetSelectionOpen").GetBoolean(),
                HasBlockingOverlay = s.GetProperty("hasBlockingOverlay").GetBoolean(),
                HasOpenModal = s.GetProperty("hasOpenModal").GetBoolean(),
                IsMapOpen = s.GetProperty("isMapOpen").GetBoolean(),
                HasPendingRemoteChoices = s.GetProperty("hasPendingRemoteChoices").GetBoolean(),
                HasCardSelectInFlight = s.GetProperty("hasCardSelectInFlight").GetBoolean(),
                CanAttemptProceed = s.GetProperty("canAttemptProceed").GetBoolean(),
                IsRetryBackoffActive = s.GetProperty("isRetryBackoffActive").GetBoolean(),
                ConsecutiveDispatchFailures = s.GetProperty("consecutiveDispatchFailures").GetInt32(),
                ProceedEnableGraceElapsed = s.GetProperty("proceedEnableGraceElapsed").GetBoolean(),
            };

            RestSiteAfkDecision actual = RestSiteAfkDecisionGate.Evaluate(snap);
            RestSiteAfkAction expectedAction = Enum.Parse<RestSiteAfkAction>(exp.GetProperty("action").GetString()!);

            Assert.True(actual.Action == expectedAction, $"[{id}] Action mismatch: actual={actual.Action}, exp={expectedAction}");
            Assert.True(actual.ShouldMarkLocalActed == exp.GetProperty("shouldMarkLocalActed").GetBoolean(), $"[{id}] ShouldMarkLocalActed mismatch");
            Assert.Equal(exp.GetProperty("reason").GetString(), actual.Reason);
        }
        Assert.True(evalCount >= 14, $"Expected >= 14 RestSiteAfk evaluate vectors, got {evalCount}");

        int botsCount = 0;
        foreach (JsonElement vec in doc.RootElement.GetProperty("aiBotsActedVectors").EnumerateArray())
        {
            botsCount++;
            string id = vec.GetProperty("id").GetString()!;
            var seatIds = new List<int>();
            var aliveMap = new Dictionary<int, bool>();
            var actedMap = new Dictionary<int, bool>();
            foreach (JsonElement st in vec.GetProperty("seats").EnumerateArray())
            {
                int seatId = st.GetProperty("seatId").GetInt32();
                seatIds.Add(seatId);
                aliveMap[seatId] = st.GetProperty("aliveAndConnected").GetBoolean();
                actedMap[seatId] = st.GetProperty("acted").GetBoolean();
            }

            bool actual = RestSiteAfkDecisionGate.AreAllAliveAiBotsActed(
                seatIds,
                sid => aliveMap[sid],
                sid => actedMap[sid]);
            Assert.True(actual == vec.GetProperty("expectedAllAliveActed").GetBoolean(), $"[{id}] AreAllAliveAiBotsActed mismatch");
        }
        Assert.True(botsCount >= 5);

        int optCount = 0;
        foreach (JsonElement vec in doc.RootElement.GetProperty("resolveOptionVectors").EnumerateArray())
        {
            optCount++;
            string id = vec.GetProperty("id").GetString()!;
            int proposed = vec.GetProperty("proposedIndex").GetInt32();
            int fallback = vec.GetProperty("fallbackIndex").GetInt32();
            bool[] flags = vec.GetProperty("optionEnabledFlags").EnumerateArray().Select(e => e.GetBoolean()).ToArray();

            int actual = RestSiteAfkDecisionGate.ResolveOptionIndex(proposed, flags, fallback);
            Assert.True(actual == vec.GetProperty("expectedIndex").GetInt32(), $"[{id}] ResolveOptionIndex mismatch: actual={actual}");
        }
        Assert.True(optCount >= 5);
    }

    // -------------------------------------------------------------------------
    // 4. SpireNetDecisionProtocol.cs + TutorDecisionCoverage.cs  <-->  BotTheSpireSpec.DecisionCoverage
    // -------------------------------------------------------------------------

    [Fact]
    public void DecisionCoverage_All14DecisionKindsAnd13CardSelectKinds_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("decision_coverage_vectors.json");

        JsonElement dks = doc.RootElement.GetProperty("decisionKinds");
        DecisionKind[] allCsKinds = Enum.GetValues<DecisionKind>();
        Assert.Equal(allCsKinds.Length, dks.GetArrayLength());

        foreach (JsonElement entry in dks.EnumerateArray())
        {
            int id = entry.GetProperty("id").GetInt32();
            string name = entry.GetProperty("name").GetString()!;
            bool expHandled = entry.GetProperty("isHandled").GetBoolean();
            bool expExempt = entry.GetProperty("isExempt").GetBoolean();
            string expSurface = entry.GetProperty("evalSurface").GetString()!;

            DecisionKind kind = Enum.Parse<DecisionKind>(name);
            Assert.Equal(id, (int)kind);

            bool actualHandled = TutorDecisionCoverage.HandledDecisions.ContainsKey(kind);
            bool actualExempt = TutorDecisionCoverage.ExemptDecisions.ContainsKey(kind);
            EvalSurface actualSurface = TutorDecisionCoverage.ResolveEvalSurface(kind);

            Assert.Equal(expHandled, actualHandled);
            Assert.Equal(expExempt, actualExempt);
            Assert.True(actualHandled ^ actualExempt, $"DecisionKind.{kind} must be strictly Handled XOR Exempt");
            Assert.Equal(expSurface, actualSurface.ToString());
        }

        JsonElement csks = doc.RootElement.GetProperty("cardSelectKinds");
        CardSelectKind[] allCsCardSelectKinds = Enum.GetValues<CardSelectKind>();
        Assert.Equal(allCsCardSelectKinds.Length, csks.GetArrayLength());

        foreach (JsonElement entry in csks.EnumerateArray())
        {
            int id = entry.GetProperty("id").GetInt32();
            string name = entry.GetProperty("name").GetString()!;
            bool expHandled = entry.GetProperty("isHandled").GetBoolean();
            bool expExempt = entry.GetProperty("isExempt").GetBoolean();
            string expLabel = entry.GetProperty("displayLabel").GetString()!;

            CardSelectKind kind = Enum.Parse<CardSelectKind>(name);
            Assert.Equal(id, (int)kind);

            bool actualHandled = TutorDecisionCoverage.HandledCardSelectKinds.ContainsKey(kind);
            bool actualExempt = TutorDecisionCoverage.ExemptCardSelectKinds.ContainsKey(kind);
            string actualLabel = TutorDecisionCoverage.FormatCardSelectKindName(kind);

            Assert.Equal(expHandled, actualHandled);
            Assert.Equal(expExempt, actualExempt);
            Assert.True(actualHandled ^ actualExempt, $"CardSelectKind.{kind} must be strictly Handled XOR Exempt");
            Assert.Equal(expLabel, actualLabel);
        }
    }

    // -------------------------------------------------------------------------
    // 5. SafeRegretProjector.cs  <-->  BotTheSpireSpec.SafeRegret
    // -------------------------------------------------------------------------

    [Fact]
    public void SafeRegret_ProjectWithExactPwin_MatchesLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("safe_regret_vectors.json");
        JsonElement vectors = doc.RootElement.GetProperty("vectors");
        int count = 0;

        foreach (JsonElement vec in vectors.EnumerateArray())
        {
            count++;
            string id = vec.GetProperty("id").GetString()!;
            int chaos = vec.GetProperty("personalityChaos").GetInt32();
            ImpulseTier tier = (ImpulseTier)vec.GetProperty("impulseTier").GetInt32();

            JsonElement candsEl = vec.GetProperty("candidates");
            int n = candsEl.GetArrayLength();
            float[] rawLogits = new float[n];
            float[] actionPwins = new float[n];
            float[] tilts = new float[n];
            bool[] nonSensical = new bool[n];
            float[] outProbs = new float[n];

            int idx = 0;
            foreach (JsonElement c in candsEl.EnumerateArray())
            {
                actionPwins[idx] = c.GetProperty("pwinBp").GetInt32() / 10000.0f;
                rawLogits[idx] = c.GetProperty("rawLogitMilli").GetInt32() / 1000.0f;
                tilts[idx] = c.GetProperty("tiltMilli").GetInt32() / 1000.0f;
                nonSensical[idx] = c.GetProperty("nonsensical").GetBoolean();
                idx++;
            }

            ProjectionResult actual = SafeRegretProjector.ProjectWithExactPwin(
                rawLogits,
                actionPwins,
                tilts,
                chaos,
                temperature: 0f,
                impulseTier: tier,
                rng: null,
                outProbs: outProbs,
                nonSensicalMask: nonSensical);

            JsonElement exp = vec.GetProperty("expected");
            int expChosen = exp.GetProperty("chosenIndex").GetInt32();
            int expOptimal = exp.GetProperty("optimalIndex").GetInt32();
            int expAdmissible = exp.GetProperty("admissibleCount").GetInt32();
            bool expClamped = exp.GetProperty("wasClamped").GetBoolean();
            float expBudget = exp.GetProperty("budgetBp").GetInt32() / 10000.0f;
            float expRegret = exp.GetProperty("regretBp").GetInt32() / 10000.0f;

            Assert.True(actual.ChosenIndex == expChosen, $"[{id}] ChosenIndex mismatch: actual={actual.ChosenIndex}, exp={expChosen}");
            Assert.True(actual.OptimalIndex == expOptimal, $"[{id}] OptimalIndex mismatch: actual={actual.OptimalIndex}, exp={expOptimal}");
            Assert.True(actual.AdmissibleCount == expAdmissible, $"[{id}] AdmissibleCount mismatch: actual={actual.AdmissibleCount}, exp={expAdmissible}");
            Assert.True(actual.WasClamped == expClamped, $"[{id}] WasClamped mismatch: actual={actual.WasClamped}, exp={expClamped}");
            Assert.InRange(MathF.Abs(actual.BudgetEpsilon - expBudget), 0f, 1e-5f);
            Assert.InRange(MathF.Abs(actual.EstimatedRegret - expRegret), 0f, 1e-5f);
            Assert.True(
                actual.EstimatedRegret <= actual.BudgetEpsilon + 1e-5f,
                $"[{id}] Safety invariant violated: regret={actual.EstimatedRegret} > budget={actual.BudgetEpsilon}");

            if (BotSoul.NormalizePersonalityChaos(chaos) == BotSoul.ChaosSubtle)
            {
                Assert.True(
                    actual.EstimatedRegret <= SafeRegretProjector.SafeSubtleBudget + 1e-5f,
                    $"[{id}] Safe Mode 1.50pp ceiling violated!");
            }
        }

        Assert.True(count >= 12, $"Expected >= 12 SafeRegret vectors, got {count}");
    }

    // =========================================================================
    // Phase 2
    // =========================================================================

    private static string? OptStr(JsonElement e) => e.ValueKind == JsonValueKind.Null ? null : e.GetString();

    /// <summary>
    /// Lean models paths with <c>"/"</c>; <c>Path.Combine</c> uses <c>'\\'</c> on Windows. Normalise the
    /// C# output so path vectors pass identically on Windows, macOS and Linux.
    /// </summary>
    private static string? NormSep(string? path) => path?.Replace('\\', '/');

    // -------------------------------------------------------------------------
    // 7. DojoSavePolicy.cs  <-->  BotTheSpireSpec.DojoSave
    // -------------------------------------------------------------------------

    [Fact]
    public void DojoSave_SlotPathAndIsolationVectors_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("dojo_save_vectors.json");
        JsonElement root = doc.RootElement;

        int slotCount = 0;
        foreach (JsonElement vec in root.GetProperty("slotVectors").EnumerateArray())
        {
            slotCount++;
            bool dojo = vec.GetProperty("isSpireDojoActive").GetBoolean();
            bool coop = vec.GetProperty("isLocalCoopAiActive").GetBoolean();
            bool mp = vec.GetProperty("isMultiplayer").GetBoolean();
            JsonElement exp = vec.GetProperty("expected");
            string tag = $"[dojo={dojo},coop={coop},mp={mp}]";

            RunSaveSlot slot = DojoSavePolicy.ResolveActiveSaveSlot(dojo, coop, mp);
            Assert.True(slot.ToString() == exp.GetProperty("slot").GetString(), $"{tag} slot mismatch: actual={slot}");
            Assert.Equal(exp.GetProperty("slotId").GetInt32(), (int)slot);

            bool redirect = DojoSavePolicy.ShouldRedirectNativeSingleplayerSaveToDojo(dojo);
            bool allowDelete = DojoSavePolicy.ShouldAllowNativeSingleplayerSaveDeletion(dojo);
            Assert.True(redirect == exp.GetProperty("shouldRedirectNativeSingleplayerSaveToDojo").GetBoolean(), $"{tag} redirect mismatch");
            Assert.True(allowDelete == exp.GetProperty("shouldAllowNativeSingleplayerSaveDeletion").GetBoolean(), $"{tag} deletion mismatch");
            // SpireDojoRun.SaveRunPrefix / DeleteCurrentRunPrefix contract: native write/delete touch Vanilla 1P only when allowed.
            Assert.True(!redirect == exp.GetProperty("nativeSaveRunWritesVanilla1p").GetBoolean(), $"{tag} native SaveRun target mismatch");
            Assert.True(allowDelete == exp.GetProperty("nativeDeleteTouchesVanilla1p").GetBoolean(), $"{tag} native delete target mismatch");
            if (dojo || coop)
            {
                Assert.NotEqual(RunSaveSlot.VanillaSingleplayer, slot);
            }
        }
        Assert.Equal(8, slotCount);

        int pathCount = 0;
        foreach (JsonElement vec in root.GetProperty("pathVectors").EnumerateArray())
        {
            pathCount++;
            string id = vec.GetProperty("id").GetString()!;
            string? dir = OptStr(vec.GetProperty("dataDir"));
            JsonElement exp = vec.GetProperty("expected");
            Assert.True(NormSep(DojoSavePolicy.GetSavedDojoRunPath(dir)) == exp.GetProperty("savedDojoRunPath").GetString(), $"[{id}] GetSavedDojoRunPath mismatch");
            Assert.True(NormSep(DojoSavePolicy.GetSavedAiRunPath(dir)) == exp.GetProperty("savedAiRunPath").GetString(), $"[{id}] GetSavedAiRunPath mismatch");
            Assert.True(NormSep(DojoSavePolicy.GetDojoSeedPath(dir)) == exp.GetProperty("dojoSeedPath").GetString(), $"[{id}] GetDojoSeedPath mismatch");
            Assert.True(NormSep(DojoSavePolicy.GetLegacyFightClubSeedPath(dir)) == exp.GetProperty("legacyFightClubSeedPath").GetString(), $"[{id}] GetLegacyFightClubSeedPath mismatch");
        }
        Assert.True(pathCount >= 5);

        int isoCount = 0;
        foreach (JsonElement vec in root.GetProperty("isolationVectors").EnumerateArray())
        {
            isoCount++;
            string id = vec.GetProperty("id").GetString()!;
            bool actual = DojoSavePolicy.IsDojoSaveIsolated(
                OptStr(vec.GetProperty("dojoSavePath")),
                OptStr(vec.GetProperty("vanillaSavePath")),
                OptStr(vec.GetProperty("aiSquadSavePath")));
            Assert.True(actual == vec.GetProperty("expectedIsolated").GetBoolean(), $"[{id}] IsDojoSaveIsolated mismatch: actual={actual}");
        }
        Assert.True(isoCount >= 10);
    }

    [Fact]
    public void DojoSave_LegacySeedMigrationVectors_MatchLeanSpecAndNeverTouchVanilla1P()
    {
        using JsonDocument doc = LoadVectors("dojo_save_vectors.json");
        int count = 0;

        foreach (JsonElement vec in doc.RootElement.GetProperty("seedMigrationVectors").EnumerateArray())
        {
            count++;
            string id = vec.GetProperty("id").GetString()!;
            string tmp = Path.Combine(Path.GetTempPath(), $"bts_lean_dojo_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tmp);
            try
            {
                string? primary = OptStr(vec.GetProperty("dojoSeedContents"));
                string? legacy = OptStr(vec.GetProperty("legacyFightClubSeedContents"));
                if (primary != null) File.WriteAllText(Path.Combine(tmp, DojoSavePolicy.DojoSeedFileName), primary);
                if (legacy != null) File.WriteAllText(Path.Combine(tmp, DojoSavePolicy.LegacyFightClubSeedFileName), legacy);

                // Sentinel Vanilla 1P save co-located in the same directory (worst case) must stay byte-identical.
                string vanilla = Path.Combine(tmp, "current_run.save");
                byte[] vanillaBytes = { 0x56, 0x31, 0x50, 0x00, 0xFF, 0x42 };
                File.WriteAllBytes(vanilla, vanillaBytes);
                DateTime vanillaMtime = File.GetLastWriteTimeUtc(vanilla);
                string[] before = Directory.GetFiles(tmp).Select(f => Path.GetFileName(f)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

                bool blank = vec.GetProperty("dataDirIsBlank").GetBoolean();
                string? actual = DojoSavePolicy.ReadPersistedDojoSeedWithLegacyFallback(blank ? null : tmp);

                Assert.True(actual == OptStr(vec.GetProperty("expectedSeed")), $"[{id}] seed mismatch: actual='{actual}'");
                Assert.Equal(vanillaBytes, File.ReadAllBytes(vanilla));
                Assert.Equal(vanillaMtime, File.GetLastWriteTimeUtc(vanilla));
                string[] after = Directory.GetFiles(tmp).Select(f => Path.GetFileName(f)!).OrderBy(n => n, StringComparer.Ordinal).ToArray();
                Assert.Equal(before, after);
                foreach (JsonElement touched in vec.GetProperty("touchedFiles").EnumerateArray())
                {
                    Assert.NotEqual("current_run.save", touched.GetString());
                }
            }
            finally
            {
                Directory.Delete(tmp, recursive: true);
            }
        }

        Assert.True(count >= 7, $"Expected >= 7 seed migration vectors, got {count}");
    }

    // -------------------------------------------------------------------------
    // 8. NegotiationGate.cs  <-->  BotTheSpireSpec.Negotiation
    // -------------------------------------------------------------------------

    /// <summary>Deterministic PRNG realising the Lean oracle bit <c>rawComply = roll &lt; pComply</c>.</summary>
    private sealed class FixedRollRandom : Random
    {
        private readonly double _roll;
        public FixedRollRandom(double roll) { _roll = roll; }
        public override double NextDouble() => _roll;
        protected override double Sample() => _roll;
    }

    [Fact]
    public void Negotiation_TraceVectors_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("negotiation_vectors.json");
        int traces = 0;
        int evals = 0;

        foreach (JsonElement vec in doc.RootElement.GetProperty("traceVectors").EnumerateArray())
        {
            traces++;
            string id = vec.GetProperty("id").GetString()!;
            var gate = new NegotiationGate();
            int stepNo = 0;

            foreach (JsonElement step in vec.GetProperty("steps").EnumerateArray())
            {
                stepNo++;
                string op = step.GetProperty("op").GetString()!;
                if (op == "ResetCombat")
                {
                    gate.ResetCombat();
                    continue;
                }
                Assert.Equal("Evaluate", op);
                evals++;

                JsonElement r = step.GetProperty("request");
                JsonElement o = step.GetProperty("oracle");
                JsonElement exp = step.GetProperty("expected");
                string tag = $"[{id} step {stepNo}]";
                string quirk = r.GetProperty("quirk").GetString()!;

                var req = new NegotiationRequest
                {
                    SeatIndex = r.GetProperty("seatIndex").GetInt32(),
                    DirectiveKind = Enum.Parse<DirectiveKind>(r.GetProperty("directive").GetString()!),
                    BotName = "LeanVector",
                    Personality = "Balanced",
                    OceanTag = "",
                    Agreeableness = r.GetProperty("agreeableness").GetInt32(),
                    Quirk = quirk,
                    RelationshipScore = r.GetProperty("relationshipScore").GetInt32(),
                    MoodTilt = 0f,
                    Urgency = r.GetProperty("urgencyPermille").GetInt32() / 1000f,
                    ChaosLevel = r.GetProperty("chaosLevel").GetInt32(),
                    SafeMode = r.GetProperty("safeMode").GetBoolean(),
                    ForceComply = r.GetProperty("forceComply").GetBoolean(),
                    BotHp = 60,
                    BotMaxHp = 60,
                    HumanHp = 40,
                    HumanMaxHp = 80,
                    TargetContext = "Jaw Worm",
                    NowMs = r.GetProperty("nowMs").GetUInt64(),
                };

                bool rawComply = o.GetProperty("rawComply").GetBoolean();
                var rng = new FixedRollRandom(rawComply ? 0.0 : 0.999999999);
                NegotiationDecision dec = gate.Evaluate(in req, rng);

                // Validate the oracle realisation itself whenever the outcome depends on it.
                if (o.GetProperty("lowComplianceRelevant").GetBoolean())
                {
                    bool low = dec.ComplianceProbability < 0.65f;
                    Assert.True(low == o.GetProperty("lowCompliance").GetBoolean(),
                        $"{tag} oracle realisation mismatch: pComply={dec.ComplianceProbability}");
                }

                NegotiationOutcome expOutcome = Enum.Parse<NegotiationOutcome>(exp.GetProperty("outcome").GetString()!);
                Assert.True(dec.Outcome == expOutcome, $"{tag} Outcome mismatch: actual={dec.Outcome}, exp={expOutcome}");
                Assert.True(dec.ApplyMechanicalDirective == exp.GetProperty("applyMechanicalDirective").GetBoolean(), $"{tag} ApplyMechanicalDirective mismatch");
                Assert.True(dec.CreatesMendDebt == exp.GetProperty("createsMendDebt").GetBoolean(), $"{tag} CreatesMendDebt mismatch");
                Assert.True(dec.EscalationStep == exp.GetProperty("escalationStep").GetInt32(), $"{tag} EscalationStep mismatch: actual={dec.EscalationStep}");
                Assert.True(dec.WasSafeModeClamped == exp.GetProperty("wasSafeModeClamped").GetBoolean(), $"{tag} WasSafeModeClamped mismatch");

                PendingNegotiation pend = gate.GetPending(req.SeatIndex);
                Assert.True(pend.IsActive == exp.GetProperty("pendingActive").GetBoolean(), $"{tag} pending IsActive mismatch");
                Assert.True(pend.AskCount == exp.GetProperty("pendingAskCount").GetInt32(), $"{tag} pending AskCount mismatch: actual={pend.AskCount}");
            }
        }

        Assert.True(traces >= 21, $"Expected >= 21 Negotiation trace vectors, got {traces}");
        Assert.True(evals >= 30, $"Expected >= 30 Negotiation evaluations, got {evals}");
    }

    // -------------------------------------------------------------------------
    // 9. FilmRoomRingBuffer (FilmRoomModels.cs)  <-->  BotTheSpireSpec.FilmRoomBuffer
    // -------------------------------------------------------------------------

    [Fact]
    public void FilmRoomBuffer_TraceVectors_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("film_room_buffer_vectors.json");
        int traces = 0;

        foreach (JsonElement vec in doc.RootElement.GetProperty("traceVectors").EnumerateArray())
        {
            traces++;
            string id = vec.GetProperty("id").GetString()!;
            int capacity = vec.GetProperty("capacity").GetInt32();
            var buffer = new FilmRoomRingBuffer(capacity);
            int stepNo = 0;

            foreach (JsonElement step in vec.GetProperty("steps").EnumerateArray())
            {
                stepNo++;
                string tag = $"[{id} step {stepNo}]";
                JsonElement add = step.GetProperty("add");
                JsonElement exp = step.GetProperty("expected");

                var moment = new FilmRoomMoment
                {
                    Id = add.GetProperty("id").GetString()!,
                    Kind = Enum.Parse<FilmRoomMomentKind>(add.GetProperty("kind").GetString()!),
                    Floor = add.GetProperty("floor").GetInt32(),
                    SeatIndex = add.GetProperty("seatIndex").GetInt32(),
                    ScorePriority = add.GetProperty("scorePriority").GetInt32(),
                    DeltaPp = add.GetProperty("deltaPp").GetInt32(),
                    ScreenshotPngBytes = add.GetProperty("hasScreenshot").GetBoolean() ? new byte[] { 0x89, 0x50 } : null,
                };

                bool returned = buffer.TryAdd(moment);
                Assert.True(returned == exp.GetProperty("returned").GetBoolean(), $"{tag} TryAdd return mismatch: actual={returned}");
                Assert.True(buffer.Count == exp.GetProperty("count").GetInt32(), $"{tag} Count mismatch: actual={buffer.Count}");
                Assert.True(buffer.Count <= capacity, $"{tag} capacity invariant violated");
                Assert.True(buffer.ManualClipCount == exp.GetProperty("manualClipCount").GetInt32(), $"{tag} ManualClipCount mismatch");

                List<FilmRoomMoment> ordered = buffer.GetOrderedMoments();
                JsonElement expOrdered = exp.GetProperty("orderedMoments");
                Assert.True(ordered.Count == expOrdered.GetArrayLength(), $"{tag} ordered length mismatch");
                int i = 0;
                foreach (JsonElement em in expOrdered.EnumerateArray())
                {
                    FilmRoomMoment am = ordered[i++];
                    Assert.True(am.Id == em.GetProperty("id").GetString(), $"{tag} moment #{i} Id mismatch: actual={am.Id}, exp={em.GetProperty("id").GetString()}");
                    Assert.True(am.SequenceId == em.GetProperty("sequenceId").GetInt64(), $"{tag} moment #{i} SequenceId mismatch: actual={am.SequenceId}");
                    Assert.True((am.ScreenshotPngBytes != null) == em.GetProperty("hasScreenshot").GetBoolean(), $"{tag} moment #{i} screenshot mismatch");
                }
            }
        }

        Assert.True(traces >= 13, $"Expected >= 13 FilmRoomBuffer trace vectors, got {traces}");
    }

    // -------------------------------------------------------------------------
    // 10. TutorGolfGrader.Pure.cs  <-->  BotTheSpireSpec.GolfGrader
    // -------------------------------------------------------------------------

    private static TutorGolfGradeInput GolfInputFromVector(JsonElement inp) => new TutorGolfGradeInput
    {
        LegalChoiceCount = inp.GetProperty("legalChoiceCount").GetInt32(),
        ChoseGmTop = inp.GetProperty("choseGmTop").GetBoolean(),
        ChosenProb = inp.GetProperty("chosenBp").GetInt32() / 10000f,
        BestProb = inp.GetProperty("bestBp").GetInt32() / 10000f,
        HasCalibratedPwin = inp.GetProperty("hasCalibratedPwin").GetBoolean(),
        DeltaPwinPp = inp.GetProperty("deltaPwinCpp").GetInt32() / 100f,
        ChosenLabel = "Strike",
        GmLabel = "Bash",
        SurfaceName = "Combat",
        Floor = 3,
        CritiqueContext = null,
    };

    [Fact]
    public void GolfGrader_GradeMulliganAndScorecardVectors_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("golf_grader_vectors.json");
        var inputsById = new Dictionary<string, TutorGolfGradeInput>(StringComparer.Ordinal);
        int count = 0;

        foreach (JsonElement vec in doc.RootElement.GetProperty("gradeVectors").EnumerateArray())
        {
            count++;
            string id = vec.GetProperty("id").GetString()!;
            JsonElement exp = vec.GetProperty("expected");
            TutorGolfGradeInput input = GolfInputFromVector(vec.GetProperty("input"));
            inputsById[id] = input;

            TutorGolfVerdict v = TutorGolfGrader.GradeMove(input);
            TutorMoveGrade expGrade = Enum.Parse<TutorMoveGrade>(exp.GetProperty("grade").GetString()!);
            Assert.True(v.IsRated == exp.GetProperty("isRated").GetBoolean(), $"[{id}] IsRated mismatch");
            Assert.True(v.Grade == expGrade, $"[{id}] Grade mismatch: actual={v.Grade}, exp={expGrade}");
            Assert.True(v.IsMistake == exp.GetProperty("isMistake").GetBoolean(), $"[{id}] IsMistake mismatch");
            JsonElement expDelta = exp.GetProperty("deltaPwinCpp");
            if (expDelta.ValueKind != JsonValueKind.Null)
            {
                Assert.InRange(MathF.Abs(v.DeltaPwinPp - expDelta.GetInt32() / 100f), 0f, 1e-4f);
            }
            JsonElement oracle = exp.GetProperty("estimatorOracleCpp");
            if (oracle.ValueKind != JsonValueKind.Null)
            {
                // Lean treats EstimateDeltaPwinPp as an opaque input; validate the C# realisation of that oracle (±1 cpp).
                Assert.True(MathF.Abs(v.DeltaPwinPp - oracle.GetInt32() / 100f) <= 0.01f,
                    $"[{id}] estimator oracle mismatch: actual={v.DeltaPwinPp}pp, oracle={oracle.GetInt32()}cpp");
            }
            if (!v.IsRated)
            {
                Assert.Equal(100f, v.MoveAccuracyPct);
            }

            Assert.True(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, true, v) == exp.GetProperty("mulliganGolfOn").GetBoolean(), $"[{id}] Mulligan(Golf,on) mismatch");
            Assert.True(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, false, v) == exp.GetProperty("mulliganGolfOff").GetBoolean(), $"[{id}] Mulligan(Golf,off) mismatch");
            Assert.True(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Live, true, v) == exp.GetProperty("mulliganLiveOn").GetBoolean(), $"[{id}] Mulligan(Live,on) mismatch");
        }
        Assert.True(count >= 20, $"Expected >= 20 GolfGrader vectors, got {count}");
        Assert.False(TutorGolfGrader.ShouldTriggerMulligan(TutorPlayMode.Golf, true, null));

        JsonElement sc = doc.RootElement.GetProperty("scorecardVector");
        var stats = new TutorGolfSessionStats();
        foreach (JsonElement sid in sc.GetProperty("recordSequence").EnumerateArray())
        {
            stats.Record(TutorGolfGrader.GradeMove(inputsById[sid.GetString()!]));
        }
        JsonElement se = sc.GetProperty("expected");
        Assert.Equal(se.GetProperty("totalGraded").GetInt32(), stats.TotalGraded);
        Assert.Equal(se.GetProperty("bestCount").GetInt32(), stats.BestCount);
        Assert.Equal(se.GetProperty("goodCount").GetInt32(), stats.GoodCount);
        Assert.Equal(se.GetProperty("inaccuracyCount").GetInt32(), stats.InaccuracyCount);
        Assert.Equal(se.GetProperty("blunderCount").GetInt32(), stats.BlunderCount);
        Assert.InRange(MathF.Abs(stats.CumulativeDeltaPwinLostPp - se.GetProperty("cumulativeLostCpp").GetInt32() / 100f), 0f, 1e-3f);
    }

    // -------------------------------------------------------------------------
    // 11. MoveBadgeVisibility.cs  <-->  BotTheSpireSpec.MoveBadges
    // -------------------------------------------------------------------------

    [Fact]
    public void MoveBadges_AllVectorFamilies_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("move_badges_vectors.json");
        JsonElement root = doc.RootElement;

        int maskCount = 0;
        foreach (JsonElement vec in root.GetProperty("maskVectors").EnumerateArray())
        {
            maskCount++;
            string id = vec.GetProperty("id").GetString()!;
            float[] raw = vec.GetProperty("rawPpm").EnumerateArray().Select(e => e.GetInt32() / 1_000_000f).ToArray();
            bool[] mask = vec.GetProperty("legalMask").EnumerateArray().Select(e => e.GetBoolean()).ToArray();
            int cnt = vec.GetProperty("count").GetInt32();
            float[] dest = Enumerable.Repeat(-1f, raw.Length).ToArray();

            int ret = MoveBadgeVisibility.MaskAndRenormalizeLegalProbs(raw, mask, cnt, dest);
            JsonElement exp = vec.GetProperty("expected");
            Assert.True(ret == exp.GetProperty("returnValue").GetInt32(), $"[{id}] return mismatch: actual={ret}");

            int[] expBp = exp.GetProperty("destBp").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            for (int i = 0; i < expBp.Length; i++)
            {
                int actualBp = (int)MathF.Round(dest[i] * 10000f);
                if (ret == 1 && mask[i])
                {
                    Assert.True(actualBp == 10000, $"[{id}] lone legal action must be exactly 100%: actual={actualBp}bp");
                }
                Assert.True(Math.Abs(actualBp - expBp[i]) <= 1, $"[{id}] dest[{i}] mismatch: actual={actualBp}bp, exp={expBp[i]}bp");
            }
            for (int i = expBp.Length; i < dest.Length; i++)
            {
                Assert.True(dest[i] == -1f, $"[{id}] dest[{i}] beyond n must stay untouched");
            }
        }
        Assert.True(maskCount >= 10);

        int etCount = 0;
        foreach (JsonElement vec in root.GetProperty("endTurnBadgeVectors").EnumerateArray())
        {
            etCount++;
            string id = vec.GetProperty("id").GetString()!;
            CombatEndTurnBadgeDecision d = MoveBadgeVisibility.DecideCombatEndTurnBadge(
                fromTutor: true,
                hasEndTurnAction: vec.GetProperty("hasEndTurnAction").GetBoolean(),
                endTurnAlreadyInMainSlots: vec.GetProperty("endTurnAlreadyInMainSlots").GetBoolean(),
                renormalizedEndTurnProb: vec.GetProperty("renormalizedEndTurnBp").GetInt32() / 10000f,
                otherPlayableActions: vec.GetProperty("otherPlayableActions").GetInt32(),
                otherHighlightedActions: vec.GetProperty("otherHighlightedActions").GetInt32());
            JsonElement exp = vec.GetProperty("expected");
            Assert.True(d.ShowBadge == exp.GetProperty("showBadge").GetBoolean(), $"[{id}] ShowBadge mismatch");
            Assert.True(d.IsLowWarn == exp.GetProperty("isLowWarn").GetBoolean(), $"[{id}] IsLowWarn mismatch");
            Assert.True(d.DisplayPct == exp.GetProperty("displayPct").GetInt32(), $"[{id}] DisplayPct mismatch: actual={d.DisplayPct}");
        }
        Assert.True(etCount >= 13);

        int supCount = 0;
        foreach (JsonElement vec in root.GetProperty("suppressVectors").EnumerateArray())
        {
            supCount++;
            bool ft = vec.GetProperty("fromTutor").GetBoolean();
            int n = vec.GetProperty("distinctLegalChoices").GetInt32();
            Assert.True(MoveBadgeVisibility.ShouldSuppressForcedSingleChoice(ft, n) == vec.GetProperty("expectedSuppress").GetBoolean(), $"[suppress ft={ft} n={n}] mismatch");
        }
        Assert.Equal(10, supCount);

        int sfCount = 0;
        foreach (JsonElement vec in root.GetProperty("showFeedVectors").EnumerateArray())
        {
            sfCount++;
            bool afk = vec.GetProperty("isAfkAutopilot").GetBoolean();
            bool tut = vec.GetProperty("isTutorEffective").GetBoolean();
            bool badges = vec.GetProperty("showTutorMoveBadges").GetBoolean();
            string tag = $"[afk={afk},tutor={tut},badges={badges}]";
            Assert.True(MoveBadgeVisibility.ShouldShow(afk, tut, badges) == vec.GetProperty("expectedShouldShow").GetBoolean(), $"{tag} ShouldShow mismatch");
            Assert.True(MoveBadgeVisibility.ShouldFeedFromTutor(afk, tut, badges) == vec.GetProperty("expectedShouldFeedFromTutor").GetBoolean(), $"{tag} ShouldFeedFromTutor mismatch");
        }
        Assert.Equal(8, sfCount);

        int thrCount = 0;
        foreach (JsonElement vec in root.GetProperty("thresholdVectors").EnumerateArray())
        {
            thrCount++;
            int rank = vec.GetProperty("rankIndex").GetInt32();
            int bp = vec.GetProperty("probabilityBp").GetInt32();
            Assert.True(MoveBadgeVisibility.MeetsDisplayThreshold(rank, bp / 10000f) == vec.GetProperty("expectedMeets").GetBoolean(), $"[threshold rank={rank} bp={bp}] mismatch");
        }
        Assert.True(thrCount >= 10);

        int rankCount = 0;
        foreach (JsonElement vec in root.GetProperty("rankVectors").EnumerateArray())
        {
            rankCount++;
            string id = vec.GetProperty("id").GetString()!;
            ActionGroupInput[] inputs = vec.GetProperty("rows").EnumerateArray().Select(r => new ActionGroupInput
            {
                RowIndex = r.GetProperty("rowIndex").GetInt32(),
                GroupKey = r.GetProperty("groupKey").GetString()!,
                Probability = r.GetProperty("probPpm").GetInt32() / 1_000_000f,
                RowScore = r.GetProperty("scoreMicro").ValueKind == JsonValueKind.Null
                    ? float.NaN
                    : r.GetProperty("scoreMicro").GetInt32() / 1_000_000f,
            }).ToArray();
            JsonElement exp = vec.GetProperty("expected");

            List<RankedActionGroup> ranked = MoveBadgeVisibility.RankActionGroups(inputs);
            JsonElement expRanked = exp.GetProperty("ranked");
            Assert.True(ranked.Count == expRanked.GetArrayLength(), $"[{id}] ranked count mismatch: actual={ranked.Count}");
            int i = 0;
            foreach (JsonElement eg in expRanked.EnumerateArray())
            {
                RankedActionGroup g = ranked[i];
                string tag = $"[{id} rank #{i}]";
                Assert.True(g.GroupKey == eg.GetProperty("groupKey").GetString(), $"{tag} GroupKey mismatch: actual={g.GroupKey}");
                Assert.True(g.RepresentativeRow == eg.GetProperty("representativeRow").GetInt32(), $"{tag} RepresentativeRow mismatch: actual={g.RepresentativeRow}");
                Assert.True(g.RankIndex == eg.GetProperty("rankIndex").GetInt32(), $"{tag} RankIndex mismatch");
                int bp = (int)MathF.Round(g.TotalProbability * 10000f);
                Assert.True(Math.Abs(bp - eg.GetProperty("totalBp").GetInt32()) <= 1, $"{tag} TotalProbability mismatch: actual={bp}bp");
                Assert.True(Math.Abs(g.BestRowScore * 1_000_000.0 - eg.GetProperty("bestRowScoreMicro").GetInt32()) <= 1.0, $"{tag} BestRowScore mismatch: actual={g.BestRowScore}");
                i++;
            }

            foreach (JsonElement chk in exp.GetProperty("gmPickChecks").EnumerateArray())
            {
                string key = chk.GetProperty("groupKey").GetString()!;
                bool isGm = MoveBadgeVisibility.IsGroupGmPick(ranked, key, out RankedActionGroup matched);
                Assert.True(isGm == chk.GetProperty("expectedIsGmPick").GetBoolean(), $"[{id}] IsGroupGmPick('{key}') mismatch: actual={isGm}");
                JsonElement expRank = chk.GetProperty("expectedMatchedRank");
                if (expRank.ValueKind == JsonValueKind.Null)
                {
                    Assert.True(matched.GroupKey == null, $"[{id}] IsGroupGmPick('{key}') must not match any group");
                }
                else
                {
                    Assert.True(matched.GroupKey == key && matched.RankIndex == expRank.GetInt32(), $"[{id}] IsGroupGmPick('{key}') matched rank mismatch: actual={matched.RankIndex}");
                }
            }

            // Strict total order => with distinct RowIndex values, EVERY input permutation ranks identically.
            if (vec.GetProperty("distinctRowIndices").GetBoolean() && inputs.Length <= 6)
            {
                string Signature(List<RankedActionGroup> r) => string.Join("|", r.Select(g =>
                    $"{g.GroupKey}:{g.RepresentativeRow}:{g.RankIndex}:{BitConverter.SingleToInt32Bits(g.TotalProbability)}:{BitConverter.SingleToInt32Bits(g.BestRowScore)}"));
                string baseline = Signature(ranked);
                foreach (ActionGroupInput[] perm in Permutations(inputs))
                {
                    Assert.True(Signature(MoveBadgeVisibility.RankActionGroups(perm)) == baseline, $"[{id}] ranking depends on input row order");
                }
            }
        }
        Assert.True(rankCount >= 18, $"Expected >= 18 RankActionGroups vectors, got {rankCount}");
    }

    [Fact]
    public void MoveBadges_AimedTargetVectors_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("move_badges_vectors.json");
        JsonElement root = doc.RootElement;

        static void AssertBadge(string tag, AimedTargetBadgeDecision d, JsonElement exp)
        {
            Assert.True(d.ShowBadge == exp.GetProperty("showBadge").GetBoolean(), $"{tag} ShowBadge mismatch: actual={d.ShowBadge}");
            Assert.True(d.IsTop == exp.GetProperty("isTop").GetBoolean(), $"{tag} IsTop mismatch: actual={d.IsTop}");
            Assert.True(d.IsLowWarn == exp.GetProperty("isLowWarn").GetBoolean(), $"{tag} IsLowWarn mismatch: actual={d.IsLowWarn}");
            Assert.True(d.DisplayPct == exp.GetProperty("displayPct").GetInt32(), $"{tag} DisplayPct mismatch: actual={d.DisplayPct}");
        }

        int classifyCount = 0;
        foreach (JsonElement vec in root.GetProperty("aimedTargetClassifyVectors").EnumerateArray())
        {
            classifyCount++;
            int ppm = vec.GetProperty("probMillionths").GetInt32();
            bool g = vec.GetProperty("isGlobalBestAction").GetBoolean();
            bool b = vec.GetProperty("isBestTargetForCard").GetBoolean();
            AimedTargetBadgeDecision d = MoveBadgeVisibility.ClassifyAimedTargetBadge(ppm, g, b);
            AssertBadge($"[classify ppm={ppm} g={g} b={b}]", d, vec.GetProperty("expected"));
        }
        Assert.True(classifyCount >= 76, $"Expected >= 76 aimed-target classify vectors, got {classifyCount}");

        int rankCount = 0;
        var dest = new List<RankedAimedTarget>();
        foreach (JsonElement vec in root.GetProperty("aimedTargetRankVectors").EnumerateArray())
        {
            rankCount++;
            string id = vec.GetProperty("id").GetString()!;
            AimedTargetInput[] inputs = vec.GetProperty("targets").EnumerateArray().Select(t => new AimedTargetInput
            {
                TargetOrder = t.GetProperty("targetOrder").GetInt32(),
                JointProbability = t.GetProperty("probMillionths").GetInt32() / 1_000_000f,
                IsGlobalBestAction = t.GetProperty("isGlobalBestAction").GetBoolean(),
            }).ToArray();

            MoveBadgeVisibility.RankAimedTargets(inputs, dest);
            JsonElement expRanked = vec.GetProperty("expectedRanked");
            Assert.True(dest.Count == expRanked.GetArrayLength(), $"[{id}] ranked count mismatch: actual={dest.Count}");
            int i = 0;
            foreach (JsonElement er in expRanked.EnumerateArray())
            {
                RankedAimedTarget r = dest[i];
                string tag = $"[{id} #{i}]";
                Assert.True(r.TargetOrder == er.GetProperty("targetOrder").GetInt32(), $"{tag} TargetOrder mismatch: actual={r.TargetOrder}");
                Assert.True(r.ProbMillionths == er.GetProperty("probMillionths").GetInt32(), $"{tag} ProbMillionths mismatch: actual={r.ProbMillionths}");
                Assert.True(r.IsGlobalBestAction == er.GetProperty("isGlobalBestAction").GetBoolean(), $"{tag} IsGlobalBestAction mismatch");
                AssertBadge(tag, r.Badge, er);
                i++;
            }

            // Strict total order => every input permutation yields the identical ranking.
            if (inputs.Length <= 6)
            {
                string Sig(List<RankedAimedTarget> l) => string.Join("|", l.Select(r =>
                    $"{r.TargetOrder}:{r.ProbMillionths}:{r.IsGlobalBestAction}:{r.Badge.ShowBadge}:{r.Badge.IsTop}:{r.Badge.IsLowWarn}:{r.Badge.DisplayPct}"));
                string baseline = Sig(dest);
                var permDest = new List<RankedAimedTarget>();
                foreach (AimedTargetInput[] perm in Permutations(inputs))
                {
                    MoveBadgeVisibility.RankAimedTargets(perm, permDest);
                    Assert.True(Sig(permDest) == baseline, $"[{id}] aimed-target ranking depends on input order");
                }
            }
        }
        Assert.True(rankCount >= 16, $"Expected >= 16 aimed-target rank vectors, got {rankCount}");
    }

    // -------------------------------------------------------------------------
    // 12. TutorSemanticsPolicy.cs  <-->  BotTheSpireSpec.TutorSemantics (71 vectors)
    // -------------------------------------------------------------------------

    [Fact]
    public void TutorSemantics_All71Vectors_MatchLeanSpec100Percent()
    {
        using JsonDocument doc = LoadVectors("tutor_semantics_vectors.json");
        JsonElement root = doc.RootElement;
        int totalVectors = 0;

        // 1. Target normalization (Hamilton largest-remainder) + gold selection
        int targetCount = 0;
        foreach (JsonElement vec in root.GetProperty("targetNormVectors").EnumerateArray())
        {
            targetCount++;
            totalVectors++;
            string id = vec.GetProperty("id").GetString()!;
            int[] weights = vec.GetProperty("weights").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            int[] expectedPercents = vec.GetProperty("expectedPercents").EnumerateArray().Select(e => e.GetInt32()).ToArray();
            int expectedSum = vec.GetProperty("expectedSum").GetInt32();
            int? expectedGold = vec.GetProperty("expectedGoldIndex").ValueKind == JsonValueKind.Null
                ? null
                : vec.GetProperty("expectedGoldIndex").GetInt32();

            int[] actualPercents = TutorSemanticsPolicy.NormalizeTargetPercents(weights);
            int? actualGold = TutorSemanticsPolicy.SelectGoldTargetIndex(actualPercents, weights);

            Assert.True(expectedPercents.SequenceEqual(actualPercents),
                $"[{id}] percents mismatch: actual=[{string.Join(",", actualPercents)}], exp=[{string.Join(",", expectedPercents)}]");
            Assert.Equal(expectedSum, actualPercents.Sum());
            Assert.Equal(expectedGold, actualGold);
        }
        Assert.Equal(16, targetCount);

        // 2. Surface lookup registry (12 canonical + aliases + fail-loud gaps)
        int lookupCount = 0;
        foreach (JsonElement vec in root.GetProperty("surfaceLookupVectors").EnumerateArray())
        {
            lookupCount++;
            totalVectors++;
            string overlay = vec.GetProperty("overlayName").GetString()!;
            JsonElement exp = vec.GetProperty("expected");
            string expStatus = exp.GetProperty("status").GetString()!;

            SurfaceLookupResult actual = TutorSemanticsPolicy.LookupDecisionSurface(overlay);
            Assert.Equal(expStatus, actual.Status.ToString());
            if (expStatus == "Handled")
            {
                DecisionSurface expSurface = Enum.Parse<DecisionSurface>(exp.GetProperty("surface").GetString()!);
                Assert.Equal(expSurface, actual.Surface);
            }
            else
            {
                Assert.Equal(exp.GetProperty("overlayName").GetString()!, actual.OverlayName);
            }
        }
        Assert.Equal(18, lookupCount);

        // 3. Multi-pick non-blank guarantees
        int multiCount = 0;
        foreach (JsonElement vec in root.GetProperty("multiPickVectors").EnumerateArray())
        {
            multiCount++;
            totalVectors++;
            string id = vec.GetProperty("id").GetString()!;
            var st = new MultiPickState
            {
                Surface = Enum.Parse<DecisionSurface>(vec.GetProperty("surface").GetString()!),
                RemainingPicks = vec.GetProperty("remainingPicks").GetInt32(),
                LegalRemaining = vec.GetProperty("legalRemaining").GetInt32(),
                TutorEnabled = vec.GetProperty("tutorEnabled").GetBoolean(),
                SurfaceEnabled = vec.GetProperty("surfaceEnabled").GetBoolean(),
            };
            int actualSuggestions = TutorSemanticsPolicy.ExpectedSuggestionCount(st);
            Assert.True(vec.GetProperty("expectedSuggestionCount").GetInt32() == actualSuggestions,
                $"[{id}] ExpectedSuggestionCount mismatch: actual={actualSuggestions}");
        }
        Assert.Equal(9, multiCount);

        // 4. Unified Mulligan intercept gate (all 10 action kinds incl. RestSiteMendAlly)
        int mullCount = 0;
        foreach (JsonElement vec in root.GetProperty("mulliganVectors").EnumerateArray())
        {
            mullCount++;
            totalVectors++;
            string id = vec.GetProperty("id").GetString()!;
            bool enabled = vec.GetProperty("mulliganEnabled").GetBoolean();
            bool bypassed = vec.GetProperty("alreadyBypassed").GetBoolean();
            MulliganActionKind kind = Enum.Parse<MulliganActionKind>(vec.GetProperty("kind").GetString()!);
            int regretBps = vec.GetProperty("regretBps").GetInt32();
            int thresholdBps = vec.GetProperty("thresholdBps").GetInt32();
            MulliganDecision expDecision = Enum.Parse<MulliganDecision>(vec.GetProperty("expectedDecision").GetString()!);

            MulliganDecision actual = TutorSemanticsPolicy.EvalMulliganIntercept(enabled, bypassed, kind, regretBps, thresholdBps);
            Assert.True(expDecision == actual, $"[{id}] EvalMulliganIntercept mismatch: actual={actual}, exp={expDecision}");
        }
        Assert.Equal(15, mullCount);

        // 5. 1-based display act number
        int actCount = 0;
        foreach (JsonElement vec in root.GetProperty("displayActVectors").EnumerateArray())
        {
            actCount++;
            totalVectors++;
            int zeroBased = vec.GetProperty("zeroBasedActIndex").GetInt32();
            int expAct = vec.GetProperty("expectedDisplayAct").GetInt32();
            Assert.Equal(expAct, TutorSemanticsPolicy.DisplayActNumber(zeroBased));
        }
        Assert.Equal(5, actCount);

        // 6. HUD top-bar safe-zone clamping
        int hudCount = 0;
        foreach (JsonElement vec in root.GetProperty("hudSafeZoneVectors").EnumerateArray())
        {
            hudCount++;
            totalVectors++;
            string id = vec.GetProperty("id").GetString()!;
            var (ax, ay) = TutorSemanticsPolicy.ClampControlDeckPos(
                viewportW: vec.GetProperty("viewportW").GetInt32(),
                viewportH: vec.GetProperty("viewportH").GetInt32(),
                topBarBottomY: vec.GetProperty("topBarBottomY").GetInt32(),
                margin: vec.GetProperty("margin").GetInt32(),
                deckW: vec.GetProperty("deckW").GetInt32(),
                deckH: vec.GetProperty("deckH").GetInt32(),
                reqX: vec.GetProperty("reqX").GetInt32(),
                reqY: vec.GetProperty("reqY").GetInt32());

            Assert.True(vec.GetProperty("expectedX").GetInt32() == ax && vec.GetProperty("expectedY").GetInt32() == ay,
                $"[{id}] ClampControlDeckPos mismatch: actual=({ax},{ay}), exp=({vec.GetProperty("expectedX").GetInt32()},{vec.GetProperty("expectedY").GetInt32()})");
        }
        Assert.Equal(8, hudCount);

        Assert.Equal(71, totalVectors);
    }

    private static IEnumerable<T[]> Permutations<T>(T[] items)
    {
        if (items.Length <= 1)
        {
            yield return (T[])items.Clone();
            yield break;
        }
        for (int i = 0; i < items.Length; i++)
        {
            T[] rest = items.Where((_, j) => j != i).ToArray();
            foreach (T[] tail in Permutations(rest))
            {
                yield return new[] { items[i] }.Concat(tail).ToArray();
            }
        }
    }
}
