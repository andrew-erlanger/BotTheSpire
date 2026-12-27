using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.Brain;
using BotTheSpire.Net;
using BotTheSpire.Ui;

namespace BotTheSpire.FilmRoom;

/// <summary>
/// Full-run Film Room telemetry &amp; highlight capture singleton powering Spire Fumble Cards &amp; Bot Receipts.
/// Tracks calibrated <c>pwin%</c> sparklines, per-seat WPA (<c>Σ Δpwin</c>), GM agreement %,
/// recent squad chat/speech bubbles, RAM-only Top-5 highlight moments, non-blocking downscaled
/// viewport snapshots (<c>&lt;= 800x450</c>, throttled <c>&gt;= 2s</c>, zero P/Invokes), and the mid-run
/// <c>F9</c> ("Clip That!") manual clip hotkey with a crisp 1.8s click-through toast.
/// </summary>
public sealed class FilmRoomTracker
{
    public static FilmRoomTracker Instance { get; } = new FilmRoomTracker();

    public const int MaxThumbWidth = 800;
    public const int MaxThumbHeight = 450;
    public const ulong MinCaptureIntervalMs = 2_000UL;
    public const ulong MinManualCaptureIntervalMs = 250UL;
    public const ulong ClipToastDurationMs = 1_800UL;
    public const string ClipToastMessage = "📸 Moment clipped for Film Room!";

    private static readonly PropertyInfo? RunRngProp = typeof(RunState).GetProperty("Rng");

    private readonly FilmRoomAccumulator _acc = new FilmRoomAccumulator();
    private RunState? _trackedRun;
    private ulong _lastCaptureMs;
    private byte[]? _lastThumbBytes;
    private int _manualClipCounter;
    private readonly BotTheSpire.Ui.DeckRecentClips _recentClips = new BotTheSpire.Ui.DeckRecentClips(4);

    // Lazily-displayed 1.8s click-through toast banner for F9 manual clips
    private Control? _toastLayer;
    private PanelContainer? _toastPanel;
    private Label? _toastLabel;
    private bool _toastVisible;
    private ulong _toastStartMs;
    private ulong _toastEndMs;

    private FilmRoomTracker() { }

    /// <summary>Most recent finalized end-of-run summary (populated on run end).</summary>
    public FilmRoomRunSummary? LastCompletedSummary { get; private set; }

    public bool IsSolo => _acc.IsSolo;
    public float LastKnownPwinPct => _acc.LastKnownPwinPct;
    public bool HasPwinSample => _acc.HasPwinSample;

    /// <summary>Manual <c>F9</c> / deck 📸 clips captured this run (live counter for the 🎬 deck tab).</summary>
    public int ManualClipCount => _manualClipCounter;

    /// <summary>Up to 4 most recent manual clips, newest first (e.g. <c>F12 · Combat · F9 Clip #1 (64%)</c>).</summary>
    public IReadOnlyList<string> RecentClipLines => _recentClips.Items;

    /// <summary>Attaches the lightweight click-through F9 clip toast layer to the Godot scene root.</summary>
    public void AttachToastUi(Node root)
    {
        if (root == null || !GodotObject.IsInstanceValid(root)) return;
        if (_toastLayer != null && GodotObject.IsInstanceValid(_toastLayer)) return;

        try
        {
            Sts2Theme.EnsureFontsLoaded();
            _toastLayer = OverlayHostStack.GetLayerHost(root, 118, "BotTheSpireFilmRoomToast", OverlayScope.Global);

            StyleBoxFlat bg = new StyleBoxFlat
            {
                BgColor = Sts2Theme.ObsidianBg,
                BorderColor = Sts2Theme.BrassGold,
                BorderWidthLeft = 2,
                BorderWidthTop = 2,
                BorderWidthRight = 2,
                BorderWidthBottom = 2,
                CornerRadiusTopLeft = 8,
                CornerRadiusTopRight = 8,
                CornerRadiusBottomLeft = 8,
                CornerRadiusBottomRight = 8,
                ContentMarginLeft = 16,
                ContentMarginRight = 16,
                ContentMarginTop = 9,
                ContentMarginBottom = 9,
                ShadowColor = new Color(0f, 0f, 0f, 0.45f),
                ShadowSize = 8,
            };

            _toastPanel = new PanelContainer
            {
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            _toastPanel.AddThemeStyleboxOverride("panel", bg);

            _toastLabel = new Label
            {
                Text = ClipToastMessage,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            if (Sts2Theme.BoldFont != null)
            {
                _toastLabel.AddThemeFontOverride("font", Sts2Theme.BoldFont);
            }
            _toastLabel.AddThemeFontSizeOverride("font_size", 18);
            _toastLabel.AddThemeColorOverride("font_color", Sts2Theme.GoldText);
            _toastLabel.AddThemeColorOverride("font_outline_color", Sts2Theme.OutlineDark);
            _toastLabel.AddThemeConstantOverride("outline_size", 4);

            _toastPanel.AddChild(_toastLabel);
            _toastLayer.AddChild(_toastPanel);
        }
        catch (Exception ex)
        {
            Log.Warn($"[FilmRoom] AttachToastUi failed: {ex.Message}");
        }
    }

    /// <summary>Resets all Film Room run accumulators for a brand-new Solo or Co-op run.</summary>
    public void ResetForNewRun(RunState? run, AiPartyRun? party = null)
    {
        _trackedRun = run;
        LastCompletedSummary = null;
        _lastCaptureMs = 0UL;
        _lastThumbBytes = null;
        _manualClipCounter = 0;
        _recentClips.Clear();

        bool isSolo = party == null && (run == null || run.Players.Count <= 1);
        int ascension = run?.AscensionLevel ?? 0;
        int act = run != null ? Math.Max(1, run.CurrentActIndex + 1) : 1;
        int floor = run != null ? Math.Max(1, run.TotalFloor) : 1;
        string seed = TryExtractSeedString(run);

        int localSeat = ResolveLocalSeatIndex(run, party);
        Player? localPlayer = (run != null && localSeat >= 0 && localSeat < run.Players.Count)
            ? run.Players[localSeat]
            : (run != null && run.Players.Count > 0 ? run.Players[0] : null);
        string localChar = Config.NormalizeChar(localPlayer?.Character?.Id.Entry);
        string localName = ResolveSeatDisplayName(run, party, localPlayer, localSeat);

        _acc.ResetForNewRun(
            isSolo: isSolo,
            ascension: ascension,
            seedString: seed,
            localCharacter: localChar,
            localPlayerName: localName,
            initialAct: act,
            initialFloor: floor);

        if (run != null)
        {
            RegisterRunSeats(run, party, isSolo);
        }

        Log.Info($"[FilmRoom] Reset for new run (mode={(isSolo ? "solo" : "coop")}, asc={ascension}, seed={seed}, char={localChar})");
    }

    /// <summary>Pure-parameter reset overload for deterministic callers.</summary>
    public void ResetForNewRun(
        bool isSolo,
        int ascension,
        string seedString,
        string localCharacter,
        string localPlayerName)
    {
        _trackedRun = null;
        LastCompletedSummary = null;
        _lastCaptureMs = 0UL;
        _lastThumbBytes = null;
        _manualClipCounter = 0;
        _recentClips.Clear();
        _acc.ResetForNewRun(isSolo, ascension, seedString, localCharacter, localPlayerName);
    }

    /// <summary>
    /// Ensures Co-op seat metadata (bot names, personalities, soul summaries) is registered cleanly
    /// if <see cref="AiPartyRun"/> attaches right after <see cref="RunState"/> is created.
    /// </summary>
    public void EnsureCoopSeatsRegistered(RunState? run, AiPartyRun? party)
    {
        if (run == null) return;
        if (!ReferenceEquals(_trackedRun, run))
        {
            ResetForNewRun(run, party);
            return;
        }
        if (party != null)
        {
            _acc.UpdateRunMode(isSolo: false);
            RegisterRunSeats(run, party, isSolo: false);
        }
    }

    public void RecordPwinSample(
        int act,
        int floor,
        float pwinPct,
        string roomKind,
        float deltaPp,
        int seatIndex,
        bool isNotable = false)
    {
        _acc.RecordPwinSample(act, floor, pwinPct, roomKind, deltaPp, seatIndex, isNotable);
    }

    public void RecordPwinSample(
        RunState? run,
        int seatIndex,
        float pwinPct,
        string roomKind,
        float deltaPp,
        bool isNotable = false)
    {
        int act = run != null ? Math.Max(1, run.CurrentActIndex + 1) : 1;
        int floor = run != null ? Math.Max(1, run.TotalFloor) : 1;
        string room = !string.IsNullOrWhiteSpace(roomKind) ? roomKind : FormatRoomKind(run?.CurrentRoom);
        _acc.RecordPwinSample(act, floor, pwinPct, room, deltaPp, seatIndex, isNotable);
    }

    public FilmRoomMoment? RecordDecisionOutcome(
        int seatIndex,
        bool isBot,
        bool countTowardGmAgreement,
        bool agreedWithGm,
        float pwinBeforePct,
        float pwinAfterPct,
        float deltaPp,
        int act,
        int floor,
        string roomName,
        string character,
        string actorName,
        string playedLabel = "",
        string gmPickLabel = "",
        float gmProbPct = 0f,
        string whyText = "",
        string flavorLine = "",
        string botSoulTag = "",
        bool captureScreenshotOnMoment = true,
        bool recordSparklinePoint = true)
    {
        bool willAutoCapture =
            (isBot && deltaPp <= FilmRoomAccumulator.BotCrimeThresholdPp && !_acc.IsSolo)
            || (!isBot && deltaPp <= FilmRoomAccumulator.HumanFumbleThresholdPp)
            || (deltaPp >= FilmRoomAccumulator.ClutchThresholdPp && (!isBot || !_acc.IsSolo));

        byte[]? thumb = (willAutoCapture && captureScreenshotOnMoment)
            ? CaptureViewportThumbnailPng(allowRecentReuse: false)
            : null;

        FilmRoomMoment? captured = _acc.RecordDecisionOutcome(
            seatIndex: seatIndex,
            isBot: isBot,
            countTowardGmAgreement: countTowardGmAgreement,
            agreedWithGm: agreedWithGm,
            pwinBeforePct: pwinBeforePct,
            pwinAfterPct: pwinAfterPct,
            deltaPp: deltaPp,
            act: act,
            floor: floor,
            roomName: roomName,
            character: character,
            actorName: actorName,
            playedLabel: playedLabel,
            gmPickLabel: gmPickLabel,
            gmProbPct: gmProbPct,
            whyText: whyText,
            flavorLine: flavorLine,
            botSoulTag: botSoulTag,
            screenshotPngBytes: thumb,
            recordSparklinePoint: recordSparklinePoint);

        if (captured != null)
        {
            Log.Info($"[FilmRoom] Auto-captured {captured.Kind} (S{captured.SeatIndex} {captured.ActorName}, Act {captured.Act} F{captured.Floor}, Δ={captured.DeltaPp:+0.0;-0.0}pp, png={captured.ScreenshotPngBytes?.Length ?? 0}B)");
        }
        return captured;
    }

    /// <summary>Feeds a human decision evaluated by <see cref="BotTheSpire.Tutor.TutorWhatIfController"/>.</summary>
    public FilmRoomMoment? RecordHumanTutorDecision(
        RunState run,
        Player localPlayer,
        int seatIndex,
        bool agreedWithGm,
        float pwinBeforePct,
        float pwinAfterPct,
        float deltaPp,
        string playedLabel,
        string gmPickLabel,
        float gmProbPct,
        string whyText = "")
    {
        if (run == null) return null;
        AiPartyRun? party = AiPartyRun.Current;
        EnsureTrackedRun(run, party);

        int act = Math.Max(1, run.CurrentActIndex + 1);
        int floor = Math.Max(1, run.TotalFloor);
        string roomName = FormatRoomKind(run.CurrentRoom);
        string ch = Config.NormalizeChar(localPlayer?.Character?.Id.Entry);
        string actor = ResolveSeatDisplayName(run, party, localPlayer, seatIndex);

        return RecordDecisionOutcome(
            seatIndex: seatIndex,
            isBot: false,
            countTowardGmAgreement: true,
            agreedWithGm: agreedWithGm,
            pwinBeforePct: pwinBeforePct,
            pwinAfterPct: pwinAfterPct,
            deltaPp: deltaPp,
            act: act,
            floor: floor,
            roomName: roomName,
            character: ch,
            actorName: actor,
            playedLabel: playedLabel,
            gmPickLabel: gmPickLabel,
            gmProbPct: gmProbPct,
            whyText: whyText,
            flavorLine: "",
            botSoulTag: "",
            captureScreenshotOnMoment: true,
            recordSparklinePoint: true);
    }

    /// <summary>Feeds a live Co-op combat <c>Δpwin</c> swing for a human or AI seat from <see cref="BotTheSpire.Driver.AiSeatCoordinator"/>.</summary>
    public FilmRoomMoment? RecordCoopCombatSwing(
        AiPartyRun party,
        RunState run,
        int seatIndex,
        float pwinBeforePct,
        float pwinAfterPct,
        float deltaPp,
        string playedLabel,
        string roomName = "Combat")
    {
        if (party == null || run == null) return null;
        EnsureCoopSeatsRegistered(run, party);

        int act = Math.Max(1, run.CurrentActIndex + 1);
        int floor = Math.Max(1, run.TotalFloor);
        string room = !string.IsNullOrWhiteSpace(roomName) ? roomName : FormatRoomKind(run.CurrentRoom);

        if (seatIndex < 0 || seatIndex >= run.Players.Count)
        {
            _acc.RecordPwinSample(act, floor, pwinAfterPct, room, deltaPp, seatIndex: -1,
                isNotable: MathF.Abs(deltaPp) >= 15f);
            return null;
        }

        Player player = run.Players[seatIndex];
        bool isBot = party.IsAiSeat(seatIndex);
        string ch = Config.NormalizeChar(player.Character?.Id.Entry);
        string actor = ResolveSeatDisplayName(run, party, player, seatIndex);
        string soulTag = isBot ? BuildBotSoulTag(party, seatIndex) : "";
        string label = !string.IsNullOrWhiteSpace(playedLabel) ? playedLabel : "Turn Play";

        return RecordDecisionOutcome(
            seatIndex: seatIndex,
            isBot: isBot,
            countTowardGmAgreement: false,
            agreedWithGm: false,
            pwinBeforePct: pwinBeforePct,
            pwinAfterPct: pwinAfterPct,
            deltaPp: deltaPp,
            act: act,
            floor: floor,
            roomName: room,
            character: ch,
            actorName: actor,
            playedLabel: label,
            gmPickLabel: "",
            gmProbPct: 0f,
            whyText: isBot && deltaPp <= FilmRoomAccumulator.BotCrimeThresholdPp
                ? $"{actor} swung win chance {deltaPp:+0.0;-0.0}pp with {label}."
                : (deltaPp >= FilmRoomAccumulator.ClutchThresholdPp
                    ? $"{actor} clutched {deltaPp:+0.0}pp with {label}!"
                    : ""),
            flavorLine: "",
            botSoulTag: soulTag,
            captureScreenshotOnMoment: true,
            recordSparklinePoint: true);
    }

    /// <summary>Captures a Map Defacement / wild canvas moment from <see cref="BotTheSpire.Driver.MapDoodleCoordinator"/>.</summary>
    public bool RecordMapDefacement(
        AiPartyRun party,
        RunState run,
        int actorSeat,
        int victimSeat,
        string doodleLabel,
        string style,
        int overlapPct,
        string flavorLine)
    {
        if (party == null || run == null) return false;
        EnsureCoopSeatsRegistered(run, party);

        int safeActor = actorSeat >= 0 && actorSeat < run.Players.Count ? actorSeat : 0;
        Player actorPlayer = run.Players[safeActor];
        bool actorIsBot = party.IsAiSeat(safeActor);
        string actorName = ResolveSeatDisplayName(run, party, actorPlayer, safeActor);
        string actorChar = Config.NormalizeChar(actorPlayer.Character?.Id.Entry);

        string victimName = (victimSeat >= 0 && victimSeat < run.Players.Count)
            ? ResolveSeatDisplayName(run, party, run.Players[victimSeat], victimSeat)
            : "Squad";
        string soulTag = (victimSeat >= 0 && party.IsAiSeat(victimSeat))
            ? BuildBotSoulTag(party, victimSeat)
            : (actorIsBot ? BuildBotSoulTag(party, safeActor) : "");

        bool isWildSus = string.Equals(doodleLabel, "sus_doodle", StringComparison.OrdinalIgnoreCase);
        string playedDesc = isWildSus
            ? $"Wild Map Sketch ({overlapPct}% confidence)"
            : $"Defaced {victimName}'s '{doodleLabel}' ({style}, {overlapPct}%)";

        float pwin = _acc.LastKnownPwinPct;
        FilmRoomMoment moment = new FilmRoomMoment
        {
            Kind = FilmRoomMomentKind.MapDefacement,
            Act = Math.Max(1, run.CurrentActIndex + 1),
            Floor = Math.Max(1, run.TotalFloor),
            RoomName = "Map",
            Character = actorChar,
            SeatIndex = safeActor,
            ActorName = actorName,
            IsBot = actorIsBot,
            PwinBeforePct = pwin,
            PwinAfterPct = pwin,
            DeltaPp = 0f,
            ScorePriority = isWildSus ? 24f : 21f,
            PlayedLabel = playedDesc,
            WhyText = isWildSus
                ? "Banned from holding the map marker."
                : $"{actorName} vandalized {victimName}'s map art mid-run.",
            FlavorLine = (flavorLine ?? "").Trim(),
            BotSoulTag = soulTag,
            ScreenshotPngBytes = CaptureViewportThumbnailPng(allowRecentReuse: false),
        };

        bool kept = _acc.TryCaptureMoment(moment);
        if (kept)
        {
            Log.Info($"[FilmRoom] Captured MapDefacement ({playedDesc}, Act {moment.Act} F{moment.Floor}, png={moment.ScreenshotPngBytes?.Length ?? 0}B)");
        }
        return kept;
    }

    public void RecordChatLine(string speaker, bool isHuman, string text)
    {
        _acc.RecordChatLine(speaker, isHuman, text);
    }

    public bool TryCaptureMoment(FilmRoomMoment moment, bool captureScreenshotIfMissing = true)
    {
        if (moment == null) return false;
        if (captureScreenshotIfMissing && moment.ScreenshotPngBytes == null)
        {
            moment.ScreenshotPngBytes = CaptureViewportThumbnailPng(allowRecentReuse: false);
        }
        return _acc.TryCaptureMoment(moment);
    }

    /// <summary>
    /// Mid-run <c>F9</c> ("Clip That!") manual clip capture.
    /// Snapshots current board thumbnail, recent chat bubbles, and current <c>pwin%</c>,
    /// stores the moment in the Top-5 buffer (protected from eviction as most recent manual clip),
    /// and flashes a crisp 1.8s toast banner.
    /// </summary>
    public FilmRoomMoment? TriggerManualClip(string? note = null)
    {
        RunManager? rm = RunManager.Instance;
        RunState? run = (rm != null && rm.IsInProgress) ? rm.State : null;
        if (run == null || run.IsGameOver)
        {
            return null;
        }

        AiPartyRun? party = AiPartyRun.Current;
        EnsureTrackedRun(run, party);

        int act = Math.Max(1, run.CurrentActIndex + 1);
        int floor = Math.Max(1, run.TotalFloor);
        string roomName = FormatRoomKind(run.CurrentRoom);
        int localSeat = ResolveLocalSeatIndex(run, party);
        Player? localPlayer = (localSeat >= 0 && localSeat < run.Players.Count)
            ? run.Players[localSeat]
            : (run.Players.Count > 0 ? run.Players[0] : null);
        string ch = Config.NormalizeChar(localPlayer?.Character?.Id.Entry);
        string actor = ResolveSeatDisplayName(run, party, localPlayer, localSeat);
        float curPwin = _acc.LastKnownPwinPct;

        byte[]? thumb = CaptureViewportThumbnailPng(allowRecentReuse: true, minIntervalMs: MinManualCaptureIntervalMs);
        string cleanNote = string.IsNullOrWhiteSpace(note) ? "" : note.Trim();
        int clipNum = ++_manualClipCounter;

        FilmRoomMoment moment = new FilmRoomMoment
        {
            Kind = FilmRoomMomentKind.ManualClip,
            Act = act,
            Floor = floor,
            RoomName = roomName,
            Character = ch,
            SeatIndex = localSeat,
            ActorName = actor,
            IsBot = false,
            PwinBeforePct = curPwin,
            PwinAfterPct = curPwin,
            DeltaPp = 0f,
            ScorePriority = FilmRoomAccumulator.ComputeDefaultPriority(FilmRoomMomentKind.ManualClip, 0f, act),
            PlayedLabel = string.IsNullOrEmpty(cleanNote) ? $"F9 Clip #{clipNum} · {roomName}" : cleanNote,
            GmPickLabel = "",
            GmProbPct = 0f,
            WhyText = string.IsNullOrEmpty(cleanNote)
                ? $"Manual F9 Clip #{clipNum} at Act {act} Floor {floor} ({curPwin:0.#}% win chance)."
                : cleanNote,
            FlavorLine = string.IsNullOrEmpty(cleanNote) ? $"Clip #{clipNum} captured live with F9!" : cleanNote,
            BotSoulTag = "",
            RecentChat = _acc.SnapshotRecentChat(),
            ScreenshotPngBytes = thumb,
        };

        _acc.TryCaptureMoment(moment);
        _recentClips.Add(BotTheSpire.Ui.SquadPanelDeckMath.FormatClipLine(
            floor, roomName, clipNum, _acc.HasPwinSample ? curPwin : float.NaN));
        string toastText = clipNum <= 1 ? ClipToastMessage : $"{ClipToastMessage} (#{clipNum})";
        ShowClipToast(toastText);
        Log.Info($"[FilmRoom] Manual clip #{clipNum} captured (id={moment.Id}, Act {act} F{floor} {roomName}, pwin={curPwin:0.0}%, chat={moment.RecentChat.Count}, png={thumb?.Length ?? 0}B)");
        return moment.Clone();
    }

    public FilmRoomRunSummary BuildSummary(bool isVictory) => _acc.BuildSummary(isVictory);

    /// <summary>Finalizes and caches the completed run summary when the run ends.</summary>
    public FilmRoomRunSummary OnRunEnded(bool isVictory)
    {
        FilmRoomRunSummary summary = _acc.BuildSummary(isVictory);
        LastCompletedSummary = summary;
        Log.Info(string.Format(
            CultureInfo.InvariantCulture,
            "[FilmRoom] Run finalized (mode={0}, victory={1}, floor={2}, sparkline={3}, moments={4}, gm_agree={5:0.0}%, bot_throw={6:0.0}pp)",
            summary.IsSolo ? "solo" : "coop",
            summary.IsVictory,
            summary.FinalFloor,
            summary.Sparkline.Count,
            summary.TopMoments.Count,
            summary.GmAgreementPct,
            summary.CumulativeBotThrowPp));
        return summary;
    }

    /// <summary>
    /// Non-blocking lightweight viewport thumbnail capture (<c>&lt;= 800x450</c>, bilinear downscale,
    /// RAM-only PNG bytes via <see cref="Image.SavePngToBuffer"/>, throttled <c>&gt;= 2s</c> between
    /// readbacks, strictly zero P/Invokes and zero disk I/O).
    /// </summary>
    public byte[]? CaptureViewportThumbnailPng(bool allowRecentReuse = false, ulong minIntervalMs = MinCaptureIntervalMs)
    {
        if (Entry.IsSmokeTest) return null;

        try
        {
            ulong nowMs = Time.GetTicksMsec();
            if (_lastCaptureMs != 0UL && nowMs >= _lastCaptureMs && nowMs - _lastCaptureMs < minIntervalMs)
            {
                return allowRecentReuse ? _lastThumbBytes : null;
            }

            if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
            {
                return null;
            }

            Viewport? vp = tree.Root.GetViewport();
            ViewportTexture? tex = vp?.GetTexture();
            using Image? img = tex?.GetImage();
            if (img == null || img.GetWidth() <= 0 || img.GetHeight() <= 0)
            {
                return null;
            }

            int w = img.GetWidth();
            int h = img.GetHeight();
            if (w > MaxThumbWidth || h > MaxThumbHeight)
            {
                float scale = MathF.Min((float)MaxThumbWidth / w, (float)MaxThumbHeight / h);
                int nw = Math.Max(1, (int)MathF.Round(w * scale));
                int nh = Math.Max(1, (int)MathF.Round(h * scale));
                img.Resize(nw, nh, Image.Interpolation.Bilinear);
            }

            byte[] png = img.SavePngToBuffer();
            if (png == null || png.Length == 0)
            {
                return null;
            }

            _lastCaptureMs = nowMs;
            _lastThumbBytes = png;
            return png;
        }
        catch (Exception ex)
        {
            Log.Warn($"[FilmRoom] Viewport thumbnail capture skipped: {ex.Message}");
            return null;
        }
    }

    /// <summary>Updates the 1.8s F9 clip toast fade animation (zero allocations when hidden).</summary>
    public void TickToast()
    {
        if (!_toastVisible) return;
        if (_toastPanel == null || !GodotObject.IsInstanceValid(_toastPanel))
        {
            _toastVisible = false;
            return;
        }

        ulong nowMs = Time.GetTicksMsec();
        if (nowMs >= _toastEndMs)
        {
            _toastVisible = false;
            _toastPanel.Visible = false;
            return;
        }

        ulong ageMs = nowMs >= _toastStartMs ? nowMs - _toastStartMs : 0UL;
        ulong remMs = _toastEndMs - nowMs;
        float alpha = 1f;
        if (ageMs < 140UL)
        {
            alpha = Math.Clamp(ageMs / 140f, 0.1f, 1f);
        }
        else if (remMs < 360UL)
        {
            alpha = Math.Clamp(remMs / 360f, 0f, 1f);
        }
        _toastPanel.Modulate = new Color(1f, 1f, 1f, alpha);

        Vector2 vpSize = _toastLayer?.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920f, 1080f);
        Vector2 sz = _toastPanel.Size;
        if (sz.X < 40f) sz = new Vector2(360f, 44f);
        float safeTopY = Sts2Theme.GetSafeTopY(vpSize, pad: 10f);
        _toastPanel.Position = new Vector2(
            Math.Clamp((vpSize.X - sz.X) * 0.5f, 16f, Math.Max(16f, vpSize.X - sz.X - 16f)),
            safeTopY + 8f);
    }

    public void Shutdown()
    {
        _toastVisible = false;
        _lastThumbBytes = null;
        _trackedRun = null;
        try
        {
            if (_toastLayer != null && GodotObject.IsInstanceValid(_toastLayer))
            {
                _toastLayer.QueueFree();
            }
        }
        catch { }
        _toastLayer = null;
        _toastPanel = null;
        _toastLabel = null;
    }

    /// <summary>
    /// Displays a subtle, non-blocking click-through toast banner at the top of the screen
    /// (shared with <c>F9</c> clip confirmations and <c>F10</c> cringe-flagging confirmations).
    /// </summary>
    public void ShowSubtleToast(string text, ulong durationMs = 2_200UL)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        ShowClipToast(text, Math.Clamp(durationMs, 800UL, 5_000UL));
    }

    private void ShowClipToast(string text, ulong durationMs = ClipToastDurationMs)
    {
        if (_toastLayer == null || !GodotObject.IsInstanceValid(_toastLayer))
        {
            if (Engine.GetMainLoop() is SceneTree tree && tree.Root != null)
            {
                AttachToastUi(tree.Root);
            }
        }
        if (_toastPanel == null || _toastLabel == null
            || !GodotObject.IsInstanceValid(_toastPanel)
            || !GodotObject.IsInstanceValid(_toastLabel))
        {
            return;
        }

        ulong nowMs = Time.GetTicksMsec();
        _toastLabel.Text = text;
        _toastStartMs = nowMs;
        _toastEndMs = nowMs + durationMs;
        _toastVisible = true;
        _toastPanel.Visible = true;
        _toastPanel.Modulate = new Color(1f, 1f, 1f, 1f);
        _toastPanel.ResetSize();
        TickToast();
    }

    private void EnsureTrackedRun(RunState run, AiPartyRun? party)
    {
        if (!ReferenceEquals(_trackedRun, run))
        {
            ResetForNewRun(run, party);
        }
        else if (party != null && _acc.IsSolo)
        {
            _acc.UpdateRunMode(isSolo: false);
            RegisterRunSeats(run, party, isSolo: false);
        }
    }

    private void RegisterRunSeats(RunState run, AiPartyRun? party, bool isSolo)
    {
        int n = Math.Min(4, run.Players.Count);
        for (int s = 0; s < n; s++)
        {
            bool isBot = party != null && party.IsAiSeat(s);
            if (isSolo && isBot) continue;

            Player p = run.Players[s];
            string ch = Config.NormalizeChar(p.Character?.Id.Entry);
            string display = ResolveSeatDisplayName(run, party, p, s);
            string soul = isBot && party != null ? BuildBotSoulTag(party, s) : "Human";
            _acc.RegisterSeat(s, display, ch, isHuman: !isBot, soulSummary: soul);
        }
    }

    public static string BuildBotSoulTag(AiPartyRun party, int seat)
    {
        if (party == null) return "Bot";
        string name = party.GetSeatDisplayName(seat);
        BotSoul soul = party.GetSeatSoul(seat);
        string arch = party.GetSeatArchetype(seat);

        List<string> parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(name)) parts.Add(name.Trim());
        if (!string.IsNullOrWhiteSpace(soul.Personality)) parts.Add(soul.Personality.Trim());
        if (ArchetypeTilt.IsActive(arch)) parts.Add(arch.Trim());
        else if (!string.IsNullOrWhiteSpace(soul.Quirk)) parts.Add(soul.Quirk.Trim());

        string joined = string.Join(" · ", parts);
        if (joined.Length > 64) joined = joined.Substring(0, 61).TrimEnd() + "…";
        return string.IsNullOrWhiteSpace(joined) ? "Bot" : joined;
    }

    private static int ResolveLocalSeatIndex(RunState? run, AiPartyRun? party)
    {
        if (run == null || run.Players.Count == 0) return 0;
        if (party != null && party.HumanSeats.Count > 0)
        {
            int hs = party.HumanSeats[0];
            if (hs >= 0 && hs < run.Players.Count) return hs;
        }
        return 0;
    }

    private static string ResolveSeatDisplayName(RunState? run, AiPartyRun? party, Player? player, int seat)
    {
        if (party != null && party.IsAiSeat(seat))
        {
            string botName = party.GetSeatDisplayName(seat);
            if (!string.IsNullOrWhiteSpace(botName)) return botName;
        }

        if (party != null && player != null)
        {
            try
            {
                PlatformType plat = party.Net.Platform;
                if (plat != PlatformType.None && player.NetId != 0UL)
                {
                    string? raw = PlatformUtil.GetPlayerName(plat, player.NetId);
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        string trimmed = raw.Trim();
                        if (!ulong.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
                            && !string.Equals(trimmed, "Unknown", StringComparison.OrdinalIgnoreCase))
                        {
                            return trimmed;
                        }
                    }
                }
            }
            catch { }
        }

        if (party == null || party.HumanSeats.Count <= 1)
        {
            return "You";
        }
        return $"{Config.FormatCharTitle(player?.Character?.Id.Entry)} (P{seat + 1})";
    }

    public static string TryExtractSeedString(RunState? run)
    {
        if (run == null) return "";
        try
        {
            object? rngObj = RunRngProp?.GetValue(run);
            if (rngObj != null)
            {
                PropertyInfo? strSeed = rngObj.GetType().GetProperty("StringSeed");
                if (strSeed?.GetValue(rngObj) is string s && !string.IsNullOrWhiteSpace(s))
                {
                    return s.Trim();
                }
            }
        }
        catch { }
        return "";
    }

    private static string FormatRoomKind(AbstractRoom? room)
    {
        if (room == null) return "Spire";
        string raw = room.GetType().Name;
        if (raw.EndsWith("Room", StringComparison.Ordinal) && raw.Length > 4)
        {
            return raw.Substring(0, raw.Length - 4);
        }
        return raw;
    }
}
