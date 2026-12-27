using System;

namespace BotTheSpire.Brain.Dynamics;

/// <summary>
/// Allocation-free numeric OCEAN trait vector (<c>{-1, 0, +1}</c> for <c>low / med / high</c>)
/// parsed directly from <see cref="BotSoul.Ocean"/>. Parameterizes the dynamical operator
/// rather than acting as static additive offsets.
/// </summary>
public readonly struct OceanProfile
{
    public int O { get; init; } // Openness: Pareto tail fatness & exploration variance
    public int C { get; init; } // Conscientiousness: low-HP lock-in gain & Focus home base
    public int E { get; init; } // Extraversion: Hawkes excitation gain & baseline talkativeness
    public int A { get; init; } // Agreeableness: Warmth home base & warmth/spite asymmetry
    public int N { get; init; } // Neuroticism: Tilt shock gain & slow emotional decay (inertia)

    public static readonly OceanProfile Neutral = new OceanProfile { O = 0, C = 0, E = 0, A = 0, N = 0 };

    public static OceanProfile FromSoul(BotSoul soul) => Parse(soul.Ocean, soul.Personality);

    public static OceanProfile Parse(string? oceanTag, string? fallbackPersonality = null)
    {
        string src = string.IsNullOrWhiteSpace(oceanTag)
            ? BotSoul.CanonicalOceanForPersonality(fallbackPersonality)
            : oceanTag;

        int o = 0, c = 0, e = 0, a = 0, n = 0;
        int foundMask = 0;
        ReadOnlySpan<char> span = src.AsSpan();
        for (int i = 0; i < span.Length - 2; i++)
        {
            if (span[i + 1] != ':') continue;
            if (i > 0 && char.IsLetter(span[i - 1])) continue;

            char trait = char.ToUpperInvariant(span[i]);
            int valStart = i + 2;
            int valEnd = valStart;
            while (valEnd < span.Length && char.IsLetter(span[valEnd])) valEnd++;
            ReadOnlySpan<char> val = span.Slice(valStart, valEnd - valStart);

            int lvl = ParseLevel(val);
            switch (trait)
            {
                case 'O': o = lvl; foundMask |= 1; break;
                case 'C': c = lvl; foundMask |= 2; break;
                case 'E': e = lvl; foundMask |= 4; break;
                case 'A': a = lvl; foundMask |= 8; break;
                case 'N': n = lvl; foundMask |= 16; break;
            }
        }

        if (foundMask != 31 && !string.IsNullOrWhiteSpace(fallbackPersonality))
        {
            OceanProfile fb = Parse(BotSoul.CanonicalOceanForPersonality(fallbackPersonality), null);
            if ((foundMask & 1) == 0) o = fb.O;
            if ((foundMask & 2) == 0) c = fb.C;
            if ((foundMask & 4) == 0) e = fb.E;
            if ((foundMask & 8) == 0) a = fb.A;
            if ((foundMask & 16) == 0) n = fb.N;
        }

        return new OceanProfile { O = o, C = c, E = e, A = a, N = n };
    }

    private static int ParseLevel(ReadOnlySpan<char> val)
    {
        if (val.Equals("high".AsSpan(), StringComparison.OrdinalIgnoreCase)) return +1;
        if (val.Equals("low".AsSpan(), StringComparison.OrdinalIgnoreCase)) return -1;
        return 0;
    }
}

/// <summary>
/// Per-seat 4D live affective-cognitive state vector <c>s_i(t) = [Tilt, Hubris, Focus, Warmth]^T in [-1, +1]^4</c>.
/// </summary>
public readonly struct MoodState
{
    public float Tilt { get; init; }
    public float Hubris { get; init; }
    public float Focus { get; init; }
    public float Warmth { get; init; }

    /// <summary>Peak emotional arousal magnitude in [0, 1] for subtle voice temperature modulation.</summary>
    public float Arousal => MathF.Max(MathF.Abs(Tilt), MathF.Max(MathF.Abs(Hubris), MathF.Abs(Warmth)));

    /// <summary>
    /// Formats a compact, schema-friendly mood tag for SpireGPT prompts:
    /// <c>MOOD=HUBRIS_SPIKE</c>, <c>MOOD=TILTED</c>, <c>MOOD=LOCKED_IN</c>,
    /// <c>MOOD=SALTY</c>, <c>MOOD=WARM</c>, or <c>MOOD=CHILL</c>.
    /// </summary>
    public string FormatPromptMoodTag(ImpulseTier activeImpulse = ImpulseTier.Calm)
    {
        if (Focus >= 0.62f && Tilt < 0.72f) return "MOOD=LOCKED_IN";
        if (Tilt >= 0.50f) return "MOOD=TILTED";
        if (Hubris >= 0.50f || (activeImpulse == ImpulseTier.TailSpike && Hubris >= 0.25f))
            return "MOOD=HUBRIS_SPIKE";
        if (Focus >= 0.45f) return "MOOD=LOCKED_IN";
        if (Tilt >= 0.38f) return "MOOD=TILTED";
        if (Warmth <= -0.45f) return "MOOD=SALTY";
        if (Warmth >= 0.50f) return "MOOD=WARM";
        return "MOOD=CHILL";
    }
}

/// <summary>
/// Per-seat continuous-time dynamical mood state driven by 4 independent <see cref="PinkNoiseBank"/>
/// channels, <see cref="ParetoImpulse"/> heavy-tail spikes, and game-event kicks where
/// <see cref="BotSoul"/> OCEAN traits parameterize the dynamical operator (home base, shock gain,
/// relaxation inertia, lock-in damping, and warmth/spite asymmetry).
/// </summary>
public sealed class SeatHumanDynamics
{
    private PinkNoiseBank _tiltNoise;
    private PinkNoiseBank _hubrisNoise;
    private PinkNoiseBank _focusNoise;
    private PinkNoiseBank _warmthNoise;
    private ParetoImpulse _impulseSampler;

    private float _tilt;
    private float _hubris;
    private float _focus;
    private float _warmth;
    private ImpulseSample _lastImpulse;

    public int Seat { get; }
    public BotSoul Soul { get; private set; }
    public OceanProfile Traits { get; private set; }
    public ImpulseSample LastImpulse => _lastImpulse;

    public bool IsClown =>
        string.Equals(Soul.Personality, "Clown", StringComparison.OrdinalIgnoreCase)
        || string.Equals(Soul.Personality, "Jester", StringComparison.OrdinalIgnoreCase);

    /// <summary>Continuous OCEAN trait scores in [-1, +1] (Clown: E=+0.90, O=+0.85, C=-0.75, A=+0.75).</summary>
    public float ExtraversionScore => IsClown ? 0.90f : (0.65f * Traits.E);
    public float OpennessScore => IsClown ? 0.85f : (0.65f * Traits.O);
    public float ConscientiousnessScore => IsClown ? -0.75f : (0.65f * Traits.C);
    public float AgreeablenessScore => IsClown ? 0.75f : (0.65f * Traits.A);

    public MoodState Mood => new MoodState
    {
        Tilt = _tilt,
        Hubris = _hubris,
        Focus = _focus,
        Warmth = _warmth,
    };

    // OCEAN Dynamical Operator parameters (derived purely from Traits, never static additive constants)
    public float TiltShockGain => Traits.N switch { -1 => 0.55f, +1 => 1.60f, _ => 1.00f };
    public float TiltDecayTauSec => Traits.N switch { -1 => 35.0f, +1 => 240.0f, _ => 90.0f };
    public float TiltHomeBase => 0.08f * Traits.N;

    public float HubrisDecayTauSec => Traits.O switch { -1 => 65.0f, +1 => 140.0f, _ => 95.0f };
    public float HubrisHomeBase => (0.10f * Traits.O) - (0.06f * Traits.N) + (IsClown ? 0.06f : 0f);

    public float FocusHomeBase => 0.05f + (0.18f * Traits.C);
    public float LowHpLockInGain => Traits.C switch { -1 => 0.25f, +1 => 0.95f, _ => 0.55f };
    public float FocusDecayTauSec => Traits.C switch { -1 => 45.0f, +1 => 150.0f, _ => 85.0f };
    public float LockInDampingStrength => Traits.C switch { -1 => 0.20f, +1 => 0.78f, _ => 0.45f };

    public float WarmthHomeBase => 0.05f + (0.22f * Traits.A);
    public float WarmthPositiveGain => 1.00f + (0.35f * Traits.A); // High A warms up faster on Mends
    public float SpiteNegativeGain => 1.00f - (0.35f * Traits.A);  // Low A gets saltier on blunders
    public float WarmthDecayTauSec => Traits.A switch { -1 => 200.0f, +1 => 90.0f, _ => 130.0f };

    public float HawkesExcitationGain => IsClown
        ? 1.58f
        : Traits.E switch { -1 => 0.58f, +1 => 1.42f, _ => 1.00f };

    public SeatHumanDynamics(int seat, BotSoul soul, int seed = 1337)
    {
        Seat = Math.Clamp(seat, 0, SocialHawkesProcess.MaxSeats - 1);
        Soul = soul;
        Traits = OceanProfile.FromSoul(soul);
        Reset(seed, warmStartNoise: false);
    }

    public void ConfigureSoul(BotSoul soul, bool resetMood = false, int? seed = null)
    {
        Soul = soul;
        Traits = OceanProfile.FromSoul(soul);
        if (resetMood)
        {
            Reset(seed ?? (1337 + (Seat * 7919)), warmStartNoise: false);
        }
    }

    public void Reset(int seed, bool warmStartNoise = false)
    {
        int baseSeed = unchecked((seed * 31) + ((Seat + 1) * 7919));
        _tiltNoise = new PinkNoiseBank(baseSeed + 101, alpha: 1.0f, warmStart: warmStartNoise);
        _hubrisNoise = new PinkNoiseBank(baseSeed + 202, alpha: 1.0f, warmStart: warmStartNoise);
        _focusNoise = new PinkNoiseBank(baseSeed + 303, alpha: 1.0f, warmStart: warmStartNoise);
        _warmthNoise = new PinkNoiseBank(baseSeed + 404, alpha: 1.0f, warmStart: warmStartNoise);
        _impulseSampler = new ParetoImpulse(baseSeed + 505);

        _tilt = TiltHomeBase;
        _hubris = HubrisHomeBase;
        _focus = FocusHomeBase;
        _warmth = WarmthHomeBase;
        _lastImpulse = ImpulseSample.Zero;
    }

    /// <summary>
    /// Advances the 4D mood state by <paramref name="dtSec"/> under continuous-time exponential
    /// return-to-home-base relaxation plus 1/f pink-noise cognitive drift (zero allocations).
    /// </summary>
    public MoodState Step(float dtSec)
    {
        float dt = Math.Clamp(float.IsFinite(dtSec) ? dtSec : 1.0f, 1e-3f, 600.0f);

        float pinkTilt = _tiltNoise.Step(dt);
        float pinkHubris = _hubrisNoise.Step(dt);
        float pinkFocus = _focusNoise.Step(dt);
        float pinkWarmth = _warmthNoise.Step(dt);

        // Positive Focus (locked-in) damps tilt & hubris volatility, scaled by Conscientiousness!
        float focusDamp = 1.0f - (LockInDampingStrength * MathF.Max(0f, _focus));

        float tiltSigma = (0.045f + (0.020f * Traits.N)) * focusDamp;
        float hubrisSigma = (0.040f + (0.015f * Traits.O)) * focusDamp;
        float focusSigma = 0.030f;
        float warmthSigma = 0.028f;

        _tilt = StepAxis(_tilt, TiltHomeBase, TiltDecayTauSec, tiltSigma, pinkTilt, dt);
        _hubris = StepAxis(_hubris, HubrisHomeBase, HubrisDecayTauSec, hubrisSigma, pinkHubris, dt);
        _focus = StepAxis(_focus, FocusHomeBase, FocusDecayTauSec, focusSigma, pinkFocus, dt);
        _warmth = StepAxis(_warmth, WarmthHomeBase, WarmthDecayTauSec, warmthSigma, pinkWarmth, dt);

        return Mood;
    }

    /// <summary>Applies a game-event kick when this seat takes unblocked HP damage.</summary>
    public void OnDamageTaken(float hpLossFraction, float currentHpFraction)
    {
        float loss = Math.Clamp(float.IsFinite(hpLossFraction) ? hpLossFraction : 0f, 0f, 1f);
        float hp = Math.Clamp(float.IsFinite(currentHpFraction) ? currentHpFraction : 1f, 0f, 1f);
        if (loss <= 0f) return;

        float dangerAmp = hp < 0.45f ? 1.0f + (1.2f * (0.45f - hp)) : 1.0f;
        float lockDamp = 1.0f - (0.35f * LockInDampingStrength * MathF.Max(0f, _focus));

        // High-N spikes Tilt sharply; Low-N absorbs hits stoically.
        _tilt = ClampUnit(_tilt + (loss * 1.35f * dangerAmp * TiltShockGain * lockDamp));
        // Taking heavy damage pops Hubris quickly and raises Focus slightly for High-C seats.
        _hubris = ClampUnit(_hubris - (loss * 1.40f * dangerAmp));
        if (hp < 0.50f)
        {
            _focus = ClampUnit(_focus + (loss * 0.45f * LowHpLockInGain));
        }
    }

    /// <summary>Applies a game-event kick when the squad kills an Elite enemy.</summary>
    public void OnEliteKilled(float currentHpFraction)
    {
        float hp = Math.Clamp(float.IsFinite(currentHpFraction) ? currentHpFraction : 0.7f, 0f, 1f);
        float hubrisBoost = (0.38f + (0.28f * hp)) * (1.0f + (0.25f * Traits.O) - (0.15f * Traits.C));
        _hubris = ClampUnit(_hubris + hubrisBoost);
        _tilt = ClampUnit(_tilt - (0.22f / MathF.Max(0.6f, TiltShockGain)));
        _warmth = ClampUnit(_warmth + (0.14f * WarmthPositiveGain));
    }

    /// <summary>Applies a low-HP / boss tension kick: High-C locks in sharply, damping tilt &amp; banter.</summary>
    public void OnLowHpBoss(float currentHpFraction, bool isBoss = true)
    {
        float hp = Math.Clamp(float.IsFinite(currentHpFraction) ? currentHpFraction : 0.30f, 0f, 1f);
        float urgency = Math.Clamp((0.65f - hp) / 0.55f, 0.15f, 1.0f) * (isBoss ? 1.25f : 0.85f);

        float focusJump = 0.55f * urgency * LowHpLockInGain;
        _focus = ClampUnit(_focus + focusJump);

        // High-C dampens tilt/hubris during lock-in; Low-C + High-N still feels pressure.
        float tiltDelta = (0.18f * urgency * TiltShockGain) - (0.28f * urgency * LockInDampingStrength);
        _tilt = ClampUnit(_tilt + tiltDelta);
        _hubris = ClampUnit(_hubris - (0.30f * urgency * (0.5f + (0.5f * LockInDampingStrength))));
    }

    /// <summary>Applies a campfire Mend / ally save kick with Agreeableness warmth asymmetry.</summary>
    public void OnMendReceived(float healFraction = 0.25f)
    {
        float heal = Math.Clamp(float.IsFinite(healFraction) ? healFraction : 0.25f, 0.05f, 1.0f);
        _warmth = ClampUnit(_warmth + ((0.30f + (0.40f * heal)) * WarmthPositiveGain));
        _tilt = ClampUnit(_tilt - (0.25f * (0.7f + (0.3f * WarmthPositiveGain))));
    }

    /// <summary>
    /// Applies an observed teammate blunder kick (<paramref name="deltaPwin"/> &lt; 0) with
    /// Agreeableness spite asymmetry and Neuroticism tilt amplification.
    /// </summary>
    public void OnBlunderObserved(float deltaPwin, bool isRival = false)
    {
        if (!float.IsFinite(deltaPwin) || deltaPwin >= -0.02f) return;
        float mag = Math.Clamp(-deltaPwin / 0.18f, 0.10f, 1.50f);
        float rivalMult = isRival ? 1.45f : 1.0f;

        _warmth = ClampUnit(_warmth - (0.34f * mag * SpiteNegativeGain * rivalMult));
        _tilt = ClampUnit(_tilt + (0.28f * mag * TiltShockGain * rivalMult));
    }

    /// <summary>Draws a heavy-tailed <see cref="ParetoImpulse"/> modulated by Openness, chaos, and Focus lock-in.</summary>
    public ImpulseSample SampleImpulse(int personalityChaos)
    {
        float lockDamping = LockInDampingStrength * MathF.Max(0f, _focus);
        if (IsClown && BotSoul.NormalizePersonalityChaos(personalityChaos) != BotSoul.ChaosOff)
        {
            // Clown commits to the bit with heightened Pareto tail-spike expressiveness (still 100% projected
            // through SafeRegretProjector so Safe Mode strictly enforces Δpwin <= 1.5pp!).
            ParetoImpulse.GetParameters(
                opennessLevel: +1,
                personalityChaos: personalityChaos,
                out float alpha,
                out float maxCap,
                out float fireProb,
                out float scaleXm,
                out float spikeThreshold,
                conscientiousnessLevel: -1);
            float effFire = Math.Clamp((fireProb + 0.05f) * (1.0f - (0.45f * lockDamping)), 0.14f, 0.34f);
            float effAlpha = Math.Clamp(alpha - 0.14f + (0.30f * lockDamping), 1.25f, 3.60f);
            _lastImpulse = _impulseSampler.SampleRaw(effAlpha, maxCap + 0.25f, effFire, scaleXm, spikeThreshold);
            return _lastImpulse;
        }
        _lastImpulse = _impulseSampler.Sample(Traits.O, personalityChaos, Traits.C, lockDamping);
        return _lastImpulse;
    }

    /// <summary>Returns the compact prompt mood tag (e.g. <c>MOOD=HUBRIS_SPIKE</c>, <c>MOOD=TILTED</c>, <c>MOOD=LOCKED_IN</c>, <c>MOOD=CHILL</c>).</summary>
    public string FormatPromptMoodTag() => Mood.FormatPromptMoodTag(_lastImpulse.Tier);

    private static float StepAxis(float cur, float home, float tauSec, float noiseSigma, float pinkSample, float dt)
    {
        float phi = MathF.Exp(-dt / MathF.Max(1.0f, tauSec));
        float meanRev = home + (phi * (cur - home));
        float diffusion = noiseSigma * MathF.Sqrt(MathF.Max(0f, 1.0f - (phi * phi)));
        return ClampUnit(meanRev + (diffusion * pinkSample));
    }

    private static float ClampUnit(float v) =>
        float.IsFinite(v) ? Math.Clamp(v, -1.0f, 1.0f) : 0f;
}

/// <summary>
/// Squad-level container coordinating per-seat <see cref="SeatHumanDynamics"/> (seats 0..3)
/// and the shared 4x4 <see cref="SocialHawkesProcess"/> for SpireGPT voice silence pacing
/// and SpireNet safe-regret projection.
/// </summary>
public sealed class BotHumanDynamics
{
    public const int MaxSeats = SocialHawkesProcess.MaxSeats;

    /// <summary>Process-wide shared dynamics instance used by SpireGptVoice and TcpBrain.</summary>
    public static BotHumanDynamics Shared { get; } = new BotHumanDynamics(seed: 1337);

    private readonly object _lock = new object();
    private readonly SeatHumanDynamics[] _seats = new SeatHumanDynamics[MaxSeats];
    private readonly SocialHawkesProcess _hawkes = new SocialHawkesProcess();
    private Func<int, int, float>? _relationshipScoreProvider;

    public SocialHawkesProcess Hawkes => _hawkes;

    public BotHumanDynamics(int seed = 1337)
    {
        for (int s = 0; s < MaxSeats; s++)
        {
            _seats[s] = new SeatHumanDynamics(s, new BotSoul("Balanced", "", ""), seed + (s * 997));
        }
        RefreshHawkesWeightsLocked();
    }

    public SeatHumanDynamics GetSeat(int seat)
    {
        int idx = Math.Clamp(seat, 0, MaxSeats - 1);
        return _seats[idx];
    }

    public void ConfigureSeat(int seat, BotSoul soul, bool resetMood = false, int? seed = null)
    {
        if (seat < 0 || seat >= MaxSeats) return;
        lock (_lock)
        {
            _seats[seat].ConfigureSoul(soul, resetMood, seed);
            RefreshHawkesWeightsLocked();
        }
    }

    public void BindRelationshipProvider(Func<int, int, float>? relationshipScoreProvider)
    {
        lock (_lock)
        {
            _relationshipScoreProvider = relationshipScoreProvider;
            RefreshHawkesWeightsLocked();
        }
    }

    public void ResetRun(int seed = 1337)
    {
        lock (_lock)
        {
            for (int s = 0; s < MaxSeats; s++)
            {
                _seats[s].Reset(seed + (s * 997), warmStartNoise: false);
            }
            _hawkes.ResetState();
            RefreshHawkesWeightsLocked();
        }
    }

    public void Step(float dtSec)
    {
        lock (_lock)
        {
            for (int s = 0; s < MaxSeats; s++)
            {
                _seats[s].Step(dtSec);
            }
            _hawkes.Decay(dtSec);
            RefreshHawkesWeightsLocked();
        }
    }

    public void OnDamageTaken(int seat, float hpLossFraction, float currentHpFraction)
    {
        if (seat < 0 || seat >= MaxSeats) return;
        lock (_lock)
        {
            _seats[seat].OnDamageTaken(hpLossFraction, currentHpFraction);
            if (hpLossFraction >= 0.15f)
            {
                _hawkes.OnSocialEvent(seat, salience: Math.Clamp(hpLossFraction * 3.0f, 0.4f, 1.5f));
            }
            RefreshHawkesWeightsLocked();
        }
    }

    public void OnEliteKilled(int seat, float currentHpFraction)
    {
        if (seat < 0 || seat >= MaxSeats) return;
        lock (_lock)
        {
            _seats[seat].OnEliteKilled(currentHpFraction);
            _hawkes.OnSocialEvent(seat, salience: 1.25f);
            RefreshHawkesWeightsLocked();
        }
    }

    public void OnLowHpBoss(int seat, float currentHpFraction, bool isBoss = true)
    {
        if (seat < 0 || seat >= MaxSeats) return;
        lock (_lock)
        {
            _seats[seat].OnLowHpBoss(currentHpFraction, isBoss);
            RefreshHawkesWeightsLocked();
        }
    }

    public void OnMendReceived(int receiverSeat, int healerSeat, float healFraction = 0.25f)
    {
        if (receiverSeat < 0 || receiverSeat >= MaxSeats) return;
        lock (_lock)
        {
            _seats[receiverSeat].OnMendReceived(healFraction);
            if (healerSeat >= 0 && healerSeat < MaxSeats)
            {
                _hawkes.OnSocialEvent(healerSeat, salience: 0.9f);
            }
            RefreshHawkesWeightsLocked();
        }
    }

    public void OnBlunderObserved(int observerSeat, int blunderSeat, float deltaPwin, float relationshipScore = 0f)
    {
        if (observerSeat < 0 || observerSeat >= MaxSeats) return;
        lock (_lock)
        {
            bool isRival = relationshipScore <= -2.0f;
            _seats[observerSeat].OnBlunderObserved(deltaPwin, isRival);
            if (blunderSeat >= 0 && blunderSeat < MaxSeats)
            {
                _hawkes.OnSocialEvent(blunderSeat, salience: Math.Clamp(-deltaPwin * 8.0f, 0.5f, 1.8f));
            }
            RefreshHawkesWeightsLocked();
        }
    }

    public void OnSpeechEmitted(int speakerSeat, float salience = 1.0f)
    {
        if (speakerSeat < 0 || speakerSeat >= MaxSeats) return;
        lock (_lock)
        {
            _hawkes.OnSocialEvent(speakerSeat, salience);
        }
    }

    /// <summary>Samples a heavy-tailed impulse for <paramref name="seat"/> under <paramref name="personalityChaos"/>.</summary>
    public ImpulseSample SampleSeatImpulse(int seat, int personalityChaos)
    {
        if (seat < 0 || seat >= MaxSeats) return ImpulseSample.Zero;
        lock (_lock)
        {
            return _seats[seat].SampleImpulse(personalityChaos);
        }
    }

    /// <summary>
    /// Computes the live step-0 <c>[SILENT]</c> logit offset for <paramref name="seat"/> from
    /// <see cref="SocialHawkesProcess"/>, scaled cleanly around <paramref name="insanityLevel"/> (1..5).
    /// </summary>
    public float ComputeSilentLogitOffset(int seat, int insanityLevel = 3)
    {
        if (seat < 0 || seat >= MaxSeats) return 0f;
        lock (_lock)
        {
            // Higher insanity shifts the target rate downward so bots speak more readily while preserving Hawkes bursts.
            float targetRate = insanityLevel switch
            {
                1 => 0.090f,
                2 => 0.045f,
                3 => 0.025f,
                4 => 0.010f,
                _ => 0.003f,
            };
            return _hawkes.ComputeSilentLogitOffset(seat, targetRate);
        }
    }

    /// <summary>Formats the live prompt mood tag (e.g. <c>MOOD=HUBRIS_SPIKE</c>) for <paramref name="seat"/>.</summary>
    public string FormatPromptMoodTag(int seat)
    {
        if (seat < 0 || seat >= MaxSeats) return "MOOD=CHILL";
        lock (_lock)
        {
            return _seats[seat].FormatPromptMoodTag();
        }
    }

    /// <summary>Returns a live mood snapshot for <paramref name="seat"/>.</summary>
    public MoodState GetMood(int seat)
    {
        if (seat < 0 || seat >= MaxSeats) return default;
        lock (_lock)
        {
            return _seats[seat].Mood;
        }
    }

    private void RefreshHawkesWeightsLocked()
    {
        Span<int> ext = stackalloc int[MaxSeats];
        Span<float> focus = stackalloc float[MaxSeats];
        for (int s = 0; s < MaxSeats; s++)
        {
            ext[s] = _seats[s].Traits.E;
            focus[s] = _seats[s].Mood.Focus;
        }
        _hawkes.ConfigureFromTraitsAndRelationships(ext, _relationshipScoreProvider, focus);
    }
}
