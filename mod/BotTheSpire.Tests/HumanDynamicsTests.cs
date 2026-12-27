using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BotTheSpire.Brain;
using BotTheSpire.Brain.Dynamics;
using BotTheSpire.Telemetry;
using Xunit;
using Xunit.Abstractions;

namespace BotTheSpire.Tests;

public sealed class HumanDynamicsTests
{
    private readonly ITestOutputHelper _output;

    public HumanDynamicsTests(ITestOutputHelper output)
    {
        _output = output;
    }

    // -------------------------------------------------------------------------
    // 1. PinkNoiseBank: Welch PSD 1/f^alpha Spectral Exponent & Unit Variance
    // -------------------------------------------------------------------------

    [Fact]
    public void PinkNoiseBank_WelchPsdSlope_ProducesTruePinkNoise()
    {
        const int nSamples = 65536;
        const int segLen = 4096;
        const int hop = segLen / 2; // 50% overlap Welch estimator
        const float dt = 1.0f;

        var bank = new PinkNoiseBank(seed: 20260401, alpha: 1.0f, warmStart: true);
        double[] series = new double[nSamples];
        double sum = 0.0;
        double sumSq = 0.0;

        for (int i = 0; i < nSamples; i++)
        {
            float v = bank.Step(dt);
            Assert.True(float.IsFinite(v));
            series[i] = v;
            sum += v;
            sumSq += (double)v * v;
        }

        double mean = sum / nSamples;
        double variance = (sumSq / nSamples) - (mean * mean);

        // Fit log-log Welch PSD slope across the active 4-octave OU band:
        // f_low = 1 / (2*pi*tau_max) = 1 / (2*pi*300) ~= 0.00053, f_high = 1 / (2*pi*2) ~= 0.0796
        double alphaMeasured = EstimateWelchSpectralExponent(
            series,
            segLen,
            hop,
            fMin: 1.0 / (2.0 * Math.PI * 300.0),
            fMax: 1.0 / (2.0 * Math.PI * 2.0));

        _output.WriteLine($"PinkNoiseBank(alpha=1.0): measured_alpha={alphaMeasured:F4}, mean={mean:F4}, var={variance:F4}");

        Assert.InRange(alphaMeasured, 0.75, 1.25);
        Assert.InRange(variance, 0.75, 1.25);
        Assert.InRange(mean, -0.15, 0.15);

        // Deterministic seed reproducibility
        var bankA = new PinkNoiseBank(seed: 4242, alpha: 1.0f, warmStart: true);
        var bankB = new PinkNoiseBank(seed: 4242, alpha: 1.0f, warmStart: true);
        for (int i = 0; i < 64; i++)
        {
            Assert.Equal(bankA.Step(1.5f), bankB.Step(1.5f));
        }
    }

    [Fact]
    public void PinkNoiseBank_AlphaParameter_SteepensSpectralSlopeMonotonically()
    {
        const int nSamples = 32768;
        const int segLen = 2048;
        const int hop = segLen / 2;

        double MeasureAlpha(float targetAlpha)
        {
            var bank = new PinkNoiseBank(seed: 7771, alpha: targetAlpha, warmStart: true);
            double[] s = new double[nSamples];
            for (int i = 0; i < nSamples; i++) s[i] = bank.Step(1.0f);
            return EstimateWelchSpectralExponent(s, segLen, hop, 0.0008, 0.075);
        }

        double aLow = MeasureAlpha(0.65f);
        double aMid = MeasureAlpha(1.00f);
        double aHigh = MeasureAlpha(1.35f);

        _output.WriteLine($"PinkNoiseBank alpha sweep: 0.65->{aLow:F3}, 1.00->{aMid:F3}, 1.35->{aHigh:F3}");
        Assert.True(aLow < aMid, $"Expected alpha(0.65)={aLow:F3} < alpha(1.00)={aMid:F3}");
        Assert.True(aMid < aHigh, $"Expected alpha(1.00)={aMid:F3} < alpha(1.35)={aHigh:F3}");
    }

    // -------------------------------------------------------------------------
    // 2. SocialHawkesProcess: Goh-Barabasi Burstiness & Self-Inhibition
    // -------------------------------------------------------------------------

    [Fact]
    public void SocialHawkesProcess_ProducesBurstyHumanTiming_StrictlyHigherThanPoisson()
    {
        var hawkes = new SocialHawkesProcess();
        float rho = hawkes.ComputeSpectralRadius();
        Assert.InRange(rho, 0.35f, 0.90f);

        // Simulate 4-seat Hawkes process over 25,000s (fine dt = 0.05s)
        float[] hawkesIeis = SimulateSquadInterEventIntervals(hawkes, totalSec: 25_000f, dt: 0.05f, seed: 9001);
        double bHawkes = SocialHawkesProcess.ComputeBurstinessIndex(hawkesIeis);

        // Compare against memoryless Poisson baseline (zero cross-excitation, zero self-inhibition)
        var poisson = new SocialHawkesProcess();
        for (int i = 0; i < SocialHawkesProcess.MaxSeats; i++)
        {
            poisson.SetBaseRate(i, 0.025f);
            for (int j = 0; j < SocialHawkesProcess.MaxSeats; j++)
            {
                poisson.SetWeight(i, j, 0f);
            }
        }
        float[] poissonIeis = SimulateSquadInterEventIntervals(poisson, totalSec: 25_000f, dt: 0.05f, seed: 9002);
        double bPoisson = SocialHawkesProcess.ComputeBurstinessIndex(poissonIeis);

        _output.WriteLine(
            $"SocialHawkesProcess: rho={rho:F3}, N_hawkes={hawkesIeis.Length}, B_hawkes={bHawkes:F4}, " +
            $"N_poisson={poissonIeis.Length}, B_poisson={bPoisson:F4}");

        Assert.True(hawkesIeis.Length > 500);
        Assert.InRange(bHawkes, 0.22, 0.65);
        Assert.InRange(bPoisson, -0.08, 0.08);
        Assert.True(bHawkes > bPoisson + 0.18, $"Expected B_hawkes ({bHawkes:F4}) >> B_poisson ({bPoisson:F4})");
    }

    [Fact]
    public void SocialHawkesProcess_SelfInhibition_Asymmetry_AndSilentLogitModulation()
    {
        var hawkes = new SocialHawkesProcess();
        // Seat 1 = Gremlin (E:high), Seat 2 = Stoic (E:low), Seat 0 = Human, Seat 3 = Balanced
        ReadOnlySpan<int> ext = stackalloc int[] { 0, +1, -1, 0 };
        ReadOnlySpan<float> calmFocus = stackalloc float[] { 0f, 0f, 0f, 0f };
        // Strong Rivalry from Seat 1 -> Seat 2 (-4), Neutral from Seat 2 -> Seat 1 (0)
        float RelScore(int from, int to) => (from == 1 && to == 2) ? -4.0f : 0.0f;

        hawkes.ConfigureFromTraitsAndRelationships(ext, RelScore, calmFocus);

        // Asymmetric cross-excitation: Gremlin->Stoic response >> Stoic->Gremlin response
        float wGremlinOnStoic = hawkes.GetWeight(targetSeat: 1, actorSeat: 2);
        float wStoicOnGremlin = hawkes.GetWeight(targetSeat: 2, actorSeat: 1);
        Assert.True(wGremlinOnStoic > wStoicOnGremlin * 1.8f,
            $"Expected asymmetric W[Gremlin,Stoic]={wGremlinOnStoic:F3} >> W[Stoic,Gremlin]={wStoicOnGremlin:F3}");
        Assert.True(hawkes.ComputeSpectralRadius() <= SocialHawkesProcess.MaxSafeSpectralRadius + 0.01f);

        // When Seat 1 speaks: self-inhibition suppresses Seat 1 (higher [SILENT] offset),
        // while cross-excitation spikes Seat 3 (lower/negative [SILENT] offset)!
        float beforeS1 = hawkes.ComputeSilentLogitOffset(1);
        float beforeS3 = hawkes.ComputeSilentLogitOffset(3);
        hawkes.OnSocialEvent(actorSeat: 1, salience: 1.0f);
        float afterS1 = hawkes.ComputeSilentLogitOffset(1);
        float afterS3 = hawkes.ComputeSilentLogitOffset(3);

        Assert.True(afterS1 > beforeS1 + 0.5f, $"Self-inhibition should raise [SILENT] bias: {beforeS1:F2} -> {afterS1:F2}");
        Assert.True(afterS3 < beforeS3 - 1.5f, $"Cross-excitation should drop [SILENT] bias: {beforeS3:F2} -> {afterS3:F2}");

        // Locked-in boss focus suppresses baseline intensity & raises [SILENT] offset
        ReadOnlySpan<float> bossFocus = stackalloc float[] { 0f, 0.9f, 0.9f, 0.9f };
        hawkes.ResetState();
        float calmSilentS3 = hawkes.ComputeSilentLogitOffset(3);
        hawkes.ConfigureFromTraitsAndRelationships(ext, RelScore, bossFocus);
        float lockedInSilentS3 = hawkes.ComputeSilentLogitOffset(3);
        Assert.True(lockedInSilentS3 > calmSilentS3 + 0.8f,
            $"Locked-in Focus should quiet chatter: calm={calmSilentS3:F2}, lockedIn={lockedInSilentS3:F2}");
    }

    // -------------------------------------------------------------------------
    // 3. ParetoImpulse: Excess Kurtosis > 3.5 & 80% / 15% / 1-5% Regime
    // -------------------------------------------------------------------------

    [Fact]
    public void ParetoImpulse_ProducesHeavyTails_And80_15_5Regime()
    {
        const int n = 100_000;
        var sampler = new ParetoImpulse(seed: 314159);
        float[] mags = new float[n];
        int calm = 0, flavor = 0, spike = 0;

        ParetoImpulse.GetParameters(opennessLevel: 0, personalityChaos: BotSoul.ChaosSpicy, out _, out float expectedCap, out _, out _, out _);

        for (int i = 0; i < n; i++)
        {
            ImpulseSample s = sampler.Sample(opennessLevel: 0, personalityChaos: BotSoul.ChaosSpicy);
            Assert.InRange(s.Magnitude, 0f, expectedCap + 1e-5f);
            mags[i] = s.Magnitude;
            switch (s.Tier)
            {
                case ImpulseTier.Calm: calm++; break;
                case ImpulseTier.Flavor: flavor++; break;
                case ImpulseTier.TailSpike: spike++; break;
            }
        }

        double calmPct = (double)calm / n;
        double flavorPct = (double)flavor / n;
        double spikePct = (double)spike / n;
        double kurtosis = ParetoImpulse.ComputeExcessKurtosis(mags);

        _output.WriteLine(
            $"ParetoImpulse(O:med, Spicy): calm={calmPct * 100:F2}%, flavor={flavorPct * 100:F2}%, " +
            $"tailSpike={spikePct * 100:F2}%, excess_kurtosis={kurtosis:F2}");

        Assert.True(kurtosis > 3.5, $"Expected heavy-tail excess kurtosis > 3.5, got {kurtosis:F2}");
        Assert.InRange(calmPct, 0.76, 0.84);
        Assert.InRange(flavorPct, 0.13, 0.21);
        Assert.InRange(spikePct, 0.01, 0.05);

        // Openness controls tail fatness: High-O has strictly more tail spikes than Low-O
        var lowO = new ParetoImpulse(seed: 555);
        var highO = new ParetoImpulse(seed: 555);
        int lowSpikes = 0, highSpikes = 0;
        for (int i = 0; i < 40_000; i++)
        {
            if (lowO.Sample(opennessLevel: -1, personalityChaos: BotSoul.ChaosSpicy).IsSpike) lowSpikes++;
            if (highO.Sample(opennessLevel: +1, personalityChaos: BotSoul.ChaosSpicy).IsSpike) highSpikes++;
        }
        _output.WriteLine($"ParetoImpulse Openness tail spikes (/40k): Low-O={lowSpikes}, High-O={highSpikes}");
        Assert.True(highSpikes > lowSpikes * 2, $"Expected High-O spikes ({highSpikes}) >> Low-O spikes ({lowSpikes})");

        // ChaosOff always yields Calm with 0 magnitude
        var offSampler = new ParetoImpulse(seed: 123);
        for (int i = 0; i < 500; i++)
        {
            ImpulseSample z = offSampler.Sample(opennessLevel: +1, personalityChaos: BotSoul.ChaosOff);
            Assert.Equal(ImpulseTier.Calm, z.Tier);
            Assert.Equal(0f, z.Magnitude);
        }
    }

    // -------------------------------------------------------------------------
    // 4. SafeRegretProjector: Zero Violations Across 1,000 Combat States
    // -------------------------------------------------------------------------

    [Fact]
    public void SafeRegretProjector_SafeMode_ZeroViolationsAcross1000RandomizedCombatStates()
    {
        var rng = new Random(20260402);
        const int numStates = 1000;

        int safeViolations = 0;
        int offViolations = 0;
        int spicyViolations = 0;
        int safeClamps = 0;
        int gremlinDeviations = 0;
        int gremlinNonsensicalPicks = 0;
        float maxSafeRegret = 0f;
        float maxSpicyRegret = 0f;

        for (int s = 0; s < numStates; s++)
        {
            int nActions = rng.Next(4, 13);
            float[] rawLogits = new float[nActions];
            float[] actionPwins = new float[nActions];
            float[] adversarialTilt = new float[nActions];
            bool[] nonsensicalMask = new bool[nActions];
            float[] outProbs = new float[nActions];

            float basePwin = 0.20f + (0.65f * (float)rng.NextDouble());
            int optIdx = rng.Next(nActions);
            rawLogits[optIdx] = 2.5f + (float)rng.NextDouble();
            actionPwins[optIdx] = basePwin;

            // Construct diverse candidate actions: near-ties, moderate slips, large blunders, and a nonsensical zero-effect play
            int zeroEffectIdx = (optIdx + 1) % nActions;
            rawLogits[zeroEffectIdx] = rawLogits[optIdx] - 7.5f;
            actionPwins[zeroEffectIdx] = MathF.Max(0.01f, basePwin - 0.12f);
            nonsensicalMask[zeroEffectIdx] = true;
            adversarialTilt[zeroEffectIdx] = +12.0f; // Adversarial tilt tries to force nonsensical play!

            for (int a = 0; a < nActions; a++)
            {
                if (a == optIdx || a == zeroEffectIdx) continue;
                float regret;
                if (a == (optIdx + 2) % nActions)
                {
                    // Thematic spicy/gremlin play with ~8-18pp regret (rejected in Safe, allowed in Full Gremlin TailSpike)
                    regret = 0.08f + (0.10f * (float)rng.NextDouble());
                    rawLogits[a] = rawLogits[optIdx] - (1.2f + (1.0f * (float)rng.NextDouble()));
                    adversarialTilt[a] = +6.0f;
                }
                else
                {
                    regret = (float)rng.NextDouble() * 0.25f;
                    rawLogits[a] = rawLogits[optIdx] - (regret * 12.0f);
                    adversarialTilt[a] = ((float)rng.NextDouble() * 8.0f) - 2.0f;
                }
                actionPwins[a] = MathF.Max(0.01f, basePwin - regret);
            }

            // 1) ChaosOff: strictly 0.0pp regret
            ProjectionResult offRes = SafeRegretProjector.ProjectWithExactPwin(
                rawLogits, actionPwins, adversarialTilt, BotSoul.ChaosOff,
                temperature: 0.8f, ImpulseTier.TailSpike, rng, outProbs, nonsensicalMask);
            if (offRes.EstimatedRegret > 1e-5f || offRes.ChosenIndex != optIdx) offViolations++;

            // 2) ChaosSubtle (Safe Mode): strictly <= 1.5pp regret EVEN on TailSpike + high temp!
            ProjectionResult safeRes = SafeRegretProjector.ProjectWithExactPwin(
                rawLogits, actionPwins, adversarialTilt, BotSoul.ChaosSubtle,
                temperature: 0.6f, ImpulseTier.TailSpike, rng, outProbs, nonsensicalMask);
            float actualSafeRegret = actionPwins[optIdx] - actionPwins[safeRes.ChosenIndex];
            if (actualSafeRegret > maxSafeRegret) maxSafeRegret = actualSafeRegret;
            if (actualSafeRegret > SafeRegretProjector.SafeSubtleBudget + 1e-5f) safeViolations++;
            if (safeRes.WasClamped) safeClamps++;

            // Verify probability mass strictly sums to 1 and assigns 0 outside admissible set
            float probSum = 0f;
            for (int a = 0; a < nActions; a++)
            {
                probSum += outProbs[a];
                if (actionPwins[optIdx] - actionPwins[a] > SafeRegretProjector.SafeSubtleBudget + 1e-5f)
                {
                    Assert.Equal(0f, outProbs[a]);
                }
            }
            Assert.InRange(probSum, 0.999f, 1.001f);

            // 3) ChaosSpicy: strictly <= 5.0pp regret
            ProjectionResult spicyRes = SafeRegretProjector.ProjectWithExactPwin(
                rawLogits, actionPwins, adversarialTilt, BotSoul.ChaosSpicy,
                temperature: 0.5f, ImpulseTier.Flavor, rng, outProbs, nonsensicalMask);
            float actualSpicyRegret = actionPwins[optIdx] - actionPwins[spicyRes.ChosenIndex];
            if (actualSpicyRegret > maxSpicyRegret) maxSpicyRegret = actualSpicyRegret;
            if (actualSpicyRegret > SafeRegretProjector.SpicyBudget + 1e-5f) spicyViolations++;

            // 4) ChaosFullGremlin (TailSpike): permits genuine thematic deviations, NEVER picks nonsensical play!
            ProjectionResult gremRes = SafeRegretProjector.ProjectWithExactPwin(
                rawLogits, actionPwins, adversarialTilt, BotSoul.ChaosFullGremlin,
                temperature: 0.35f, ImpulseTier.TailSpike, rng, outProbs, nonsensicalMask);
            if (gremRes.DeviatedFromOptimal) gremlinDeviations++;
            if (gremRes.ChosenIndex == zeroEffectIdx) gremlinNonsensicalPicks++;
        }

        _output.WriteLine(
            $"SafeRegretProjector (1000 states): safeViolations={safeViolations} (maxSafe={maxSafeRegret * 100:F3}pp, clamped={safeClamps}), " +
            $"spicyViolations={spicyViolations} (maxSpicy={maxSpicyRegret * 100:F3}pp), " +
            $"gremlinDeviations={gremlinDeviations}, gremlinNonsensicalPicks={gremlinNonsensicalPicks}");

        Assert.Equal(0, offViolations);
        Assert.Equal(0, safeViolations);
        Assert.Equal(0, spicyViolations);
        Assert.Equal(0, gremlinNonsensicalPicks);
        Assert.True(safeClamps > 500, "Safe mode should actively clamp adversarial blunder tilts");
        Assert.True(gremlinDeviations > 200, "Full Gremlin Chaos Engine should permit genuine thematic deviations");
    }

    [Fact]
    public void SafeRegretProjector_LogitProxy_ClampsBadTiltsInSafeMode_AndRejectsZeroEffectInGremlin()
    {
        // Action 0 = optimal (logit 3.0), Action 1 = near tie (logit 2.85),
        // Action 2 = clear blunder (logit 0.5), Action 3 = nonsensical zero-effect (logit -5.0)
        float[] rawLogits = { 3.0f, 2.85f, 0.5f, -5.0f };
        float[] tiltTowardBlunder = { 0.0f, 0.0f, +6.0f, 0.0f };
        float[] tiltTowardNearTie = { 0.0f, +1.5f, 0.0f, 0.0f };
        float[] tiltTowardZeroEffect = { 0.0f, 0.0f, 0.0f, +15.0f };
        float[] outProbs = new float[4];

        // Safe Mode blocks blunder tilt (Action 2)
        ProjectionResult safeBlunder = SafeRegretProjector.ProjectFromLogits(
            rawLogits, statePwin: 0.50f, tiltTowardBlunder, BotSoul.ChaosSubtle,
            temperature: 0.0f, ImpulseTier.TailSpike, rng: null, outProbs);
        Assert.Equal(0, safeBlunder.ChosenIndex);
        Assert.True(safeBlunder.WasClamped);
        Assert.True(safeBlunder.EstimatedRegret <= SafeRegretProjector.SafeSubtleBudget + 1e-5f);

        // Safe Mode allows genuine near-tie flavor tilt (Action 1)
        ProjectionResult safeTie = SafeRegretProjector.ProjectFromLogits(
            rawLogits, statePwin: 0.50f, tiltTowardNearTie, BotSoul.ChaosSubtle,
            temperature: 0.0f, ImpulseTier.Flavor, rng: null, outProbs);
        Assert.Equal(1, safeTie.ChosenIndex);
        Assert.False(safeTie.WasClamped);
        Assert.True(safeTie.EstimatedRegret <= SafeRegretProjector.SafeSubtleBudget + 1e-5f);

        // Full Gremlin allows reckless blunder (Action 2) on TailSpike...
        ProjectionResult gremBlunder = SafeRegretProjector.ProjectFromLogits(
            rawLogits, statePwin: 0.50f, tiltTowardBlunder, BotSoul.ChaosFullGremlin,
            temperature: 0.0f, ImpulseTier.TailSpike, rng: null, outProbs);
        Assert.Equal(2, gremBlunder.ChosenIndex);

        // ...but STILL rejects nonsensical zero-effect Action 3 (logit gap 8.0 > 6.0, prob < 0.005)!
        ProjectionResult gremZero = SafeRegretProjector.ProjectFromLogits(
            rawLogits, statePwin: 0.50f, tiltTowardZeroEffect, BotSoul.ChaosFullGremlin,
            temperature: 0.0f, ImpulseTier.TailSpike, rng: null, outProbs);
        Assert.NotEqual(3, gremZero.ChosenIndex);
        Assert.True(gremZero.WasClamped);
    }

    // -------------------------------------------------------------------------
    // 5. BotHumanDynamics: OCEAN Dynamical Operator Tests & Mood Tags
    // -------------------------------------------------------------------------

    [Fact]
    public void BotHumanDynamics_HighNeuroticism_TiltsHarderAndDecaysSlowerThanLowNeuroticism()
    {
        var highN = new SeatHumanDynamics(1, new BotSoul("Tryhard", "O:med C:med E:med A:med N:high", ""), seed: 100);
        var lowN = new SeatHumanDynamics(1, new BotSoul("Stoic", "O:med C:med E:med A:med N:low", ""), seed: 100);

        float initHigh = highN.Mood.Tilt;
        float initLow = lowN.Mood.Tilt;

        // Identical heavy hit at 35% HP
        highN.OnDamageTaken(hpLossFraction: 0.28f, currentHpFraction: 0.35f);
        lowN.OnDamageTaken(hpLossFraction: 0.28f, currentHpFraction: 0.35f);

        float peakSpikeHigh = highN.Mood.Tilt - initHigh;
        float peakSpikeLow = lowN.Mood.Tilt - initLow;

        Assert.True(peakSpikeHigh > peakSpikeLow * 2.0f,
            $"Expected High-N tilt spike ({peakSpikeHigh:F3}) >> Low-N ({peakSpikeLow:F3})");

        // Advance 90 seconds of relaxation and compare remaining fraction above home base
        float peakExcessHigh = highN.Mood.Tilt - highN.TiltHomeBase;
        float peakExcessLow = lowN.Mood.Tilt - lowN.TiltHomeBase;
        for (int t = 0; t < 18; t++)
        {
            highN.Step(5.0f);
            lowN.Step(5.0f);
        }

        float retainedFracHigh = (highN.Mood.Tilt - highN.TiltHomeBase) / MathF.Max(1e-4f, peakExcessHigh);
        float retainedFracLow = (lowN.Mood.Tilt - lowN.TiltHomeBase) / MathF.Max(1e-4f, peakExcessLow);

        _output.WriteLine(
            $"OCEAN Neuroticism test: peakSpike HighN={peakSpikeHigh:F3} vs LowN={peakSpikeLow:F3}; " +
            $"90s retained fraction HighN={retainedFracHigh:F3} vs LowN={retainedFracLow:F3}");

        Assert.True(retainedFracHigh > retainedFracLow + 0.30f,
            $"Expected High-N to decay much slower ({retainedFracHigh:F3}) than Low-N ({retainedFracLow:F3})");
    }

    [Fact]
    public void BotHumanDynamics_HighConscientiousness_LocksInHarderAtLowHp()
    {
        var highC = new SeatHumanDynamics(2, new BotSoul("Stoic", "O:med C:high E:med A:med N:med", ""), seed: 200);
        var lowC = new SeatHumanDynamics(2, new BotSoul("Gremlin", "O:med C:low E:med A:med N:med", ""), seed: 200);

        highC.OnLowHpBoss(currentHpFraction: 0.22f, isBoss: true);
        lowC.OnLowHpBoss(currentHpFraction: 0.22f, isBoss: true);

        _output.WriteLine(
            $"OCEAN Conscientiousness low-HP boss: High-C Focus={highC.Mood.Focus:F3} ({highC.FormatPromptMoodTag()}), " +
            $"Low-C Focus={lowC.Mood.Focus:F3} ({lowC.FormatPromptMoodTag()})");

        Assert.True(highC.Mood.Focus > lowC.Mood.Focus + 0.45f,
            $"Expected High-C Focus ({highC.Mood.Focus:F3}) >> Low-C Focus ({lowC.Mood.Focus:F3})");
        Assert.Equal("MOOD=LOCKED_IN", highC.FormatPromptMoodTag());

        // High-C lock-in should also damp subsequent tilt shock from taking damage
        float highCPreTilt = highC.Mood.Tilt;
        float lowCPreTilt = lowC.Mood.Tilt;
        highC.OnDamageTaken(hpLossFraction: 0.20f, currentHpFraction: 0.20f);
        lowC.OnDamageTaken(hpLossFraction: 0.20f, currentHpFraction: 0.20f);

        float highCTiltDelta = highC.Mood.Tilt - highCPreTilt;
        float lowCTiltDelta = lowC.Mood.Tilt - lowCPreTilt;
        Assert.True(highCTiltDelta < lowCTiltDelta,
            $"Expected locked-in High-C tilt delta ({highCTiltDelta:F3}) < Low-C ({lowCTiltDelta:F3})");
    }

    [Fact]
    public void BotHumanDynamics_AgreeablenessAsymmetry_AndPromptMoodTags()
    {
        var highA = new SeatHumanDynamics(1, new BotSoul("HypeMan", "O:med C:med E:med A:high N:med", ""), seed: 300);
        var lowA = new SeatHumanDynamics(1, new BotSoul("Tryhard", "O:med C:med E:med A:low N:med", ""), seed: 300);

        // Agreeableness warmth gain on Mend
        float wHighBefore = highA.Mood.Warmth;
        float wLowBefore = lowA.Mood.Warmth;
        highA.OnMendReceived(0.30f);
        lowA.OnMendReceived(0.30f);
        Assert.True((highA.Mood.Warmth - wHighBefore) > (lowA.Mood.Warmth - wLowBefore) * 1.5f);

        // Agreeableness spite asymmetry on observed blunder
        highA.Reset(300);
        lowA.Reset(300);
        wHighBefore = highA.Mood.Warmth;
        wLowBefore = lowA.Mood.Warmth;
        highA.OnBlunderObserved(-0.18f, isRival: false);
        lowA.OnBlunderObserved(-0.18f, isRival: false);
        float dropHighA = wHighBefore - highA.Mood.Warmth;
        float dropLowA = wLowBefore - lowA.Mood.Warmth;
        Assert.True(dropLowA > dropHighA * 1.5f, $"Expected Low-A spite drop ({dropLowA:F3}) >> High-A ({dropHighA:F3})");

        // Squad-level mood tags across game events
        var squad = new BotHumanDynamics(seed: 404);
        squad.ConfigureSeat(1, new BotSoul("Gremlin", "O:high C:low E:high A:low N:med", ""), resetMood: true);
        Assert.Equal("MOOD=CHILL", squad.FormatPromptMoodTag(1));

        squad.OnEliteKilled(1, currentHpFraction: 0.90f);
        Assert.Equal("MOOD=HUBRIS_SPIKE", squad.FormatPromptMoodTag(1));

        squad.OnDamageTaken(1, hpLossFraction: 0.45f, currentHpFraction: 0.25f);
        Assert.Equal("MOOD=TILTED", squad.FormatPromptMoodTag(1));

        // Bounds check across all 4 axes in [-1, +1]
        MoodState m = squad.GetMood(1);
        Assert.InRange(m.Tilt, -1f, 1f);
        Assert.InRange(m.Hubris, -1f, 1f);
        Assert.InRange(m.Focus, -1f, 1f);
        Assert.InRange(m.Warmth, -1f, 1f);
    }

    [Fact]
    public void BotSreTelemetry_RecordDynamicsProjection_UpdatesSnapshotAndWritesJsonl()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "bts_dyn_telem_" + Guid.NewGuid().ToString("N"));
        try
        {
            BotSreTelemetry.Open(tmpDir);
            BotSreTelemetry.RecordDynamicsProjection(
                seat: 1,
                chaosLevel: BotSoul.ChaosSubtle,
                estimatedRegret: 0.012f,
                budgetEpsilon: 0.015f,
                wasClamped: true,
                deviatedFromOptimal: false,
                moodTag: "MOOD=TILTED",
                impulseTier: "TailSpike");

            SreTelemetrySnapshot snap = BotSreTelemetry.GetSnapshot();
            Assert.Equal(1, snap.DynamicsProjectionCount);
            Assert.Equal(1, snap.DynamicsProjectionClampedCount);
            Assert.InRange(snap.MaxProjectedRegretPp, 1.19, 1.21);

            BotSreTelemetry.Close();

            string jsonl = File.ReadAllText(Path.Combine(tmpDir, "BotTheSpire.sre.jsonl"));
            string? line = jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.Contains("\"dynamics_projection\"", StringComparison.Ordinal));
            Assert.NotNull(line);

            using JsonDocument doc = JsonDocument.Parse(line!);
            Assert.Equal("dynamics_projection", doc.RootElement.GetProperty("ev").GetString());
            Assert.Equal("MOOD=TILTED", doc.RootElement.GetProperty("mood").GetString());
            Assert.True(doc.RootElement.GetProperty("was_clamped").GetBoolean());
        }
        finally
        {
            BotSreTelemetry.Close();
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    // -------------------------------------------------------------------------
    // Statistical Helpers (Pure C#, zero external dependencies)
    // -------------------------------------------------------------------------

    private static float[] SimulateSquadInterEventIntervals(SocialHawkesProcess hawkes, float totalSec, float dt, int seed)
    {
        var rng = new Random(seed);
        var ieis = new List<float>(4096);
        float lastEventTime = -1f;
        int steps = (int)(totalSec / dt);

        for (int step = 0; step < steps; step++)
        {
            float t = step * dt;
            hawkes.Decay(dt);

            for (int seat = 0; seat < SocialHawkesProcess.MaxSeats; seat++)
            {
                float p = hawkes.GetStepFireProbability(seat, dt);
                if (p > 0f && rng.NextDouble() < p)
                {
                    if (lastEventTime >= 0f)
                    {
                        float iei = t - lastEventTime;
                        if (iei > 0f) ieis.Add(iei);
                    }
                    lastEventTime = t;
                    hawkes.OnSocialEvent(seat, salience: 1.0f);
                }
            }
        }
        return ieis.ToArray();
    }

    /// <summary>
    /// Computes the log-log OLS spectral exponent alpha (where S(f) ~ 1/f^alpha) using
    /// Welch's averaged Hann-windowed periodogram via exact radix-2 Cooley-Tukey FFT.
    /// </summary>
    private static double EstimateWelchSpectralExponent(
        double[] x,
        int segLen,
        int hop,
        double fMin,
        double fMax)
    {
        int half = segLen / 2;
        double[] psd = new double[half + 1];
        double[] window = new double[segLen];
        double winNorm = 0.0;
        for (int i = 0; i < segLen; i++)
        {
            double w = 0.5 * (1.0 - Math.Cos((2.0 * Math.PI * i) / (segLen - 1)));
            window[i] = w;
            winNorm += w * w;
        }

        double[] re = new double[segLen];
        double[] im = new double[segLen];
        int segCount = 0;

        for (int start = 0; start + segLen <= x.Length; start += hop)
        {
            double segMean = 0.0;
            for (int i = 0; i < segLen; i++) segMean += x[start + i];
            segMean /= segLen;

            for (int i = 0; i < segLen; i++)
            {
                re[i] = (x[start + i] - segMean) * window[i];
                im[i] = 0.0;
            }

            Radix2Fft(re, im);

            for (int k = 1; k <= half; k++)
            {
                double magSq = (re[k] * re[k]) + (im[k] * im[k]);
                psd[k] += magSq / winNorm;
            }
            segCount++;
        }

        for (int k = 1; k <= half; k++) psd[k] /= Math.Max(1, segCount);

        // Log-log OLS regression on log10(psd[k]) = intercept - alpha * log10(f[k])
        double sumX = 0.0, sumY = 0.0, sumXX = 0.0, sumXY = 0.0;
        int count = 0;
        for (int k = 1; k <= half; k++)
        {
            double f = (double)k / segLen;
            if (f < fMin || f > fMax || psd[k] <= 1e-18) continue;
            double lx = Math.Log10(f);
            double ly = Math.Log10(psd[k]);
            sumX += lx;
            sumY += ly;
            sumXX += lx * lx;
            sumXY += lx * ly;
            count++;
        }

        Assert.True(count >= 10, $"Expected >= 10 frequency bins in fit band, got {count}");
        double slope = ((count * sumXY) - (sumX * sumY)) / ((count * sumXX) - (sumX * sumX));
        return -slope; // S(f) ~ f^(-alpha) => alpha = -slope
    }

    private static void Radix2Fft(double[] re, double[] im)
    {
        int n = re.Length;
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0)
            {
                j ^= bit;
                bit >>= 1;
            }
            j ^= bit;
            if (i < j)
            {
                (re[i], re[j]) = (re[j], re[i]);
                (im[i], im[j]) = (im[j], im[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            double ang = -2.0 * Math.PI / len;
            double wLenRe = Math.Cos(ang);
            double wLenIm = Math.Sin(ang);
            int half = len >> 1;

            for (int i = 0; i < n; i += len)
            {
                double wRe = 1.0;
                double wIm = 0.0;
                for (int k = 0; k < half; k++)
                {
                    int u = i + k;
                    int v = u + half;
                    double tRe = (re[v] * wRe) - (im[v] * wIm);
                    double tIm = (re[v] * wIm) + (im[v] * wRe);
                    re[v] = re[u] - tRe;
                    im[v] = im[u] - tIm;
                    re[u] += tRe;
                    im[u] += tIm;

                    double nextWRe = (wRe * wLenRe) - (wIm * wLenIm);
                    wIm = (wRe * wLenIm) + (wIm * wLenRe);
                    wRe = nextWRe;
                }
            }
        }
    }
}
