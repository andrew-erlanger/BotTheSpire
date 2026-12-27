using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Godot;

namespace BotTheSpire.Ui;

/// <summary>Result returned by <see cref="FumbleCardRenderer.ExportToPngAsync"/>.</summary>
public readonly struct FumbleCardExportResult
{
    public bool Success { get; }
    public string FilePath { get; }
    public string FileName { get; }
    public string ErrorMessage { get; }

    public FumbleCardExportResult(bool success, string filePath, string fileName, string errorMessage = "")
    {
        Success = success;
        FilePath = filePath ?? "";
        FileName = fileName ?? "";
        ErrorMessage = errorMessage ?? "";
    }
}

/// <summary>
/// 100% Pure-C# Godot 4 <see cref="SubViewport"/> renderer for all five Spire Fumble Cards &amp;
/// Bot Receipts templates (Concepts A, B, C, D, E) using Mega Crit's authentic low-chroma
/// dark-parchment, antique-gold, weathered-crimson, and dusty-emerald palette.
/// Uses ONLY plain Godot 4 nodes (zero custom Control subclasses, zero P/Invokes, zero Process calls —
/// 100% Steam Workshop safe).
/// </summary>
public static class FumbleCardRenderer
{
    // ---- Authentic Mega Crit Low-Chroma Card Palette (Zero TRON Neon) ----
    private static readonly Color CanvasDark = new Color(0.055f, 0.082f, 0.102f, 1f);          // #0E151A
    private static readonly Color CanvasInner = new Color(0.082f, 0.118f, 0.141f, 1f);         // #151E24
    private static readonly Color CanvasVictory = new Color(0.051f, 0.098f, 0.082f, 1f);       // #0D1915
    private static readonly Color CanvasVictoryInner = new Color(0.075f, 0.133f, 0.106f, 1f);  // #13221B

    private static readonly Color PanelSlate = new Color(0.094f, 0.137f, 0.165f, 1f);          // #18232A
    private static readonly Color PanelDeep = new Color(0.067f, 0.102f, 0.125f, 1f);           // #111A20
    private static readonly Color PanelCrimson = new Color(0.212f, 0.098f, 0.106f, 1f);        // #36191B
    private static readonly Color PanelCrimsonDeep = new Color(0.169f, 0.082f, 0.090f, 1f);    // #2B1517
    private static readonly Color PanelSage = new Color(0.094f, 0.176f, 0.145f, 1f);           // #182D25
    private static readonly Color PanelGoldOlive = new Color(0.141f, 0.165f, 0.110f, 1f);      // #242A1C
    private static readonly Color PanelCurseBody = new Color(0.165f, 0.094f, 0.114f, 1f);      // #2A181D
    private static readonly Color PanelCurseInner = new Color(0.118f, 0.078f, 0.094f, 1f);     // #1E1418

    private static readonly Color BorderBrass = new Color(0.678f, 0.561f, 0.329f, 0.90f);      // #AD8F54
    private static readonly Color BorderBrassDim = new Color(0.569f, 0.478f, 0.294f, 0.45f);   // #917A4B73
    private static readonly Color BorderSlate = new Color(0.267f, 0.369f, 0.412f, 0.55f);      // #445E698C
    private static readonly Color BorderCrimson = new Color(0.769f, 0.325f, 0.302f, 0.88f);    // #C4534D
    private static readonly Color BorderSage = new Color(0.424f, 0.639f, 0.510f, 0.82f);       // #6CA382
    private static readonly Color BorderGoldBright = new Color(0.937f, 0.784f, 0.318f, 0.95f); // #EFC851

    private static readonly Color TextCream = Sts2Theme.ParchmentText;                         // #FFF6E2
    private static readonly Color TextMuted = new Color(0.847f, 0.816f, 0.745f, 0.72f);        // #D8D0BEB8
    private static readonly Color TextDim = new Color(0.722f, 0.710f, 0.667f, 0.54f);          // #B8B5AA8A
    private static readonly Color TextGold = Sts2Theme.GoldText;                               // #EFC851
    private static readonly Color TextBrass = new Color(0.816f, 0.690f, 0.420f, 1f);           // #D0B06B
    private static readonly Color TextCrimson = new Color(0.918f, 0.431f, 0.396f, 1f);         // #EA6E65
    private static readonly Color TextCrimsonDeep = new Color(0.820f, 0.322f, 0.298f, 1f);     // #D1524C
    private static readonly Color TextSage = new Color(0.494f, 0.788f, 0.620f, 1f);            // #7EC99E
    private static readonly Color TextPlum = new Color(0.792f, 0.620f, 0.855f, 1f);            // #CA9EDA

    private static readonly Color GridLineColor = new Color(0.82f, 0.86f, 0.84f, 0.09f);
    private static readonly Color AxisLineColor = new Color(0.82f, 0.86f, 0.84f, 0.22f);

    /// <summary>Returns the canonical cross-platform directory where PNG cards are saved.</summary>
    public static string ResolveExportDirectory()
    {
        try
        {
            string userData = OS.GetUserDataDir();
            if (!string.IsNullOrWhiteSpace(userData))
            {
                return Path.Combine(userData, "BotTheSpire", "FumbleCards");
            }
        }
        catch { /* fallback below */ }

        try
        {
            return ProjectSettings.GlobalizePath("user://BotTheSpire/FumbleCards");
        }
        catch
        {
            return Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.Personal), "BotTheSpire-Cards");
        }
    }

    /// <summary>
    /// Opens the exported cards folder using Godot's Workshop-safe native OS shell APIs
    /// (zero <c>System.Diagnostics.Process</c>, zero P/Invokes).
    /// </summary>
    public static bool OpenExportFolder(string? customDir = null)
    {
        try
        {
            string dir = string.IsNullOrWhiteSpace(customDir) ? ResolveExportDirectory() : customDir;
            Directory.CreateDirectory(dir);
#if WORKSHOP_BUILD
            DisplayServer.ClipboardSet(dir);
            return true;
#else
            Error err = OS.ShellShowInFileManager(dir, true);
            if (err == Error.Ok) return true;
            return OS.ShellOpen(dir) == Error.Ok;
#endif
        }
        catch (Exception ex)
        {
            Log.Warn($"[FilmRoom] OpenExportFolder failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Creates an offscreen <see cref="SubViewport"/> sized to the native card dimensions
    /// (<c>900×1200</c> or <c>1280×720</c>) with <see cref="SubViewport.UpdateMode.Once"/> so it
    /// renders crisply once for live gallery preview with 0ms per-frame ongoing GPU overhead.
    /// </summary>
    public static SubViewport CreatePreviewViewport(
        FumbleCardTemplate template,
        FumbleCardPayload payload,
        int momentIndex = 0)
    {
        Sts2Theme.EnsureFontsLoaded();
        (int width, int height) = FumbleCardFileHelper.GetCanvasSize(template);

        var vp = new SubViewport
        {
            Name = $"FilmRoomViewport_{template}",
            Size = new Vector2I(width, height),
            RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
            RenderTargetClearMode = SubViewport.ClearMode.Always,
            TransparentBg = false,
            GuiDisableInput = true,
            HandleInputLocally = false,
        };

        Control root = BuildCardRoot(template, payload, momentIndex);
        vp.AddChild(root);
        return vp;
    }

    /// <summary>
    /// Renders the requested card template into an offscreen <see cref="SubViewport"/>,
    /// waits 2 rendered frames cleanly, and writes a crisp full-resolution PNG via
    /// <c>Image.SavePng</c>. Disposes the temporary <see cref="SubViewport"/> immediately after export.
    /// </summary>
    public static async Task<FumbleCardExportResult> ExportToPngAsync(
        Node hostNode,
        FumbleCardTemplate template,
        FumbleCardPayload payload,
        int momentIndex = 0,
        string? customOutputDir = null)
    {
        if (hostNode == null || !GodotObject.IsInstanceValid(hostNode))
        {
            return new FumbleCardExportResult(false, "", "", "Host node unavailable.");
        }

        SceneTree? tree = hostNode.GetTree();
        if (tree == null)
        {
            return new FumbleCardExportResult(false, "", "", "SceneTree unavailable.");
        }

        FumbleMomentCard moment = payload.ResolveMoment(template, momentIndex);
        int floorForName = moment.Floor > 0 ? moment.Floor : payload.FinalFloor;
        string fileName = FumbleCardFileHelper.BuildExportFileName(
            template,
            payload.HostCharacterId,
            floorForName,
            DateTime.UtcNow);
        string dir = string.IsNullOrWhiteSpace(customOutputDir) ? ResolveExportDirectory() : customOutputDir;
        string fullPath = Path.Combine(dir, fileName);

        SubViewport? vp = null;
        try
        {
            Directory.CreateDirectory(dir);
            vp = CreatePreviewViewport(template, payload, momentIndex);
            hostNode.AddChild(vp);

            // Trigger render and wait 2 process frames + post-draw so layout & GPU rasterization settle cleanly.
            vp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            await hostNode.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            vp.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            await hostNode.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            await WaitForFramePostDrawAsync(hostNode, tree);

            ViewportTexture? vpTex = vp.GetTexture();
            Image? img = vpTex?.GetImage();
            if (img == null || img.IsEmpty())
            {
                return new FumbleCardExportResult(false, fullPath, fileName, "Rendered viewport image was empty.");
            }

            Error saveErr = img.SavePng(fullPath);
            if (saveErr != Error.Ok)
            {
                return new FumbleCardExportResult(false, fullPath, fileName, $"SavePng failed ({saveErr}).");
            }

            Log.Info($"[FilmRoom] Exported {template} card PNG -> {fullPath} ({img.GetWidth()}x{img.GetHeight()}).");
            return new FumbleCardExportResult(true, fullPath, fileName);
        }
        catch (Exception ex)
        {
            Log.Warn($"[FilmRoom] ExportToPngAsync failed: {ex.Message}");
            return new FumbleCardExportResult(false, fullPath, fileName, ex.Message);
        }
        finally
        {
            if (vp != null && GodotObject.IsInstanceValid(vp))
            {
                vp.GetParent()?.RemoveChild(vp);
                vp.QueueFree();
            }
        }
    }

    private static async Task WaitForFramePostDrawAsync(Node hostNode, SceneTree tree)
    {
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action? handler = null;
            handler = () =>
            {
                RenderingServer.FramePostDraw -= handler;
                tcs.TrySetResult(true);
            };
            RenderingServer.FramePostDraw += handler;

            Task frameFallback = Task.Delay(120);
            await Task.WhenAny(tcs.Task, frameFallback);
            if (!tcs.Task.IsCompleted)
            {
                RenderingServer.FramePostDraw -= handler;
                if (GodotObject.IsInstanceValid(hostNode))
                {
                    await hostNode.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                }
            }
        }
        catch
        {
            // Safe fallback if post-draw hook is unavailable
        }
    }

    /// <summary>Builds the root plain-Godot <see cref="Control"/> tree for any of the 5 templates.</summary>
    public static Control BuildCardRoot(
        FumbleCardTemplate template,
        FumbleCardPayload payload,
        int momentIndex = 0)
    {
        Sts2Theme.EnsureFontsLoaded();
        FumbleMomentCard moment = payload.ResolveMoment(template, momentIndex);

        return template switch
        {
            FumbleCardTemplate.ConceptA_FomoReceipt => BuildConceptA_FomoReceipt(payload, moment),
            FumbleCardTemplate.ConceptB_CurseCard => BuildConceptB_CurseCard(payload, moment),
            FumbleCardTemplate.ConceptC_BotReceipt => BuildConceptC_BotReceipt(payload, moment),
            FumbleCardTemplate.ConceptD_WideAutopsy => BuildConceptD_WideAutopsy(payload, moment),
            FumbleCardTemplate.ConceptE_CarryTrophy => BuildConceptE_CarryTrophy(payload),
            _ => BuildConceptA_FomoReceipt(payload, moment),
        };
    }

    // =========================================================================
    //  CONCEPT A (900x1200) — FOMO DARK-PARCHMENT FUMBLE RECEIPT
    // =========================================================================
    private static Control BuildConceptA_FomoReceipt(FumbleCardPayload payload, FumbleMomentCard moment)
    {
        (Control root, VBoxContainer body) = CreateCardShell(900, 1200, CanvasDark, CanvasInner, BorderBrass, outerPad: 22, innerPad: 26);

        // 1. Header Row
        HBoxContainer header = MakeHBox(14);
        body.AddChild(header);

        header.AddChild(MakeEmblemBadge("✕", PanelCrimson, BorderCrimson, TextCrimson, sizePx: 50, fontSize: 22));

        VBoxContainer titleCol = MakeVBox(2, expandH: true);
        header.AddChild(titleCol);
        string modeEyebrow = payload.IsSolo ? "SLAY THE SPIRE 2 · SOLO RUN AUTOPSY" : "SLAY THE SPIRE 2 · CO-OP RUN AUTOPSY";
        titleCol.AddChild(MakeLabel(modeEyebrow, 13, TextMuted, bold: true, outline: 1));
        titleCol.AddChild(MakeLabel("THE SPIRE FUMBLE CARD", 30, TextGold, bold: true, outline: 3));

        HBoxContainer badgeGroup = MakeHBox(8);
        badgeGroup.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        header.AddChild(badgeGroup);
        badgeGroup.AddChild(MakePill(payload.IsSolo ? "1P SOLO" : $"{Math.Max(2, payload.SquadSize)}P CO-OP", PanelGoldOlive, BorderBrass, TextGold, 13));
        string ascTag = payload.Ascension > 0 ? $" · A{payload.Ascension}" : "";
        badgeGroup.AddChild(MakePill($"{FormatCharUpper(payload.HostCharacterId)}{ascTag}", PanelSlate, BorderSlate, TextCream, 13));

        body.AddChild(MakeHairline(BorderBrassDim));

        // 2. Hero Delta Banner (-41.8% WIN PROB)
        bool isNegative = moment.DeltaPwin < 0f;
        PanelContainer heroBox = MakeFlatPanel(
            isNegative ? PanelCrimson : PanelSage,
            isNegative ? BorderCrimson : BorderSage,
            borderW: 2, radius: 14, padH: 26, padV: 22);
        body.AddChild(heroBox);

        HBoxContainer heroRow = MakeHBox(18);
        heroBox.AddChild(heroRow);

        VBoxContainer heroLeft = MakeVBox(6, expandH: true);
        heroRow.AddChild(heroLeft);
        string heroEyebrow = moment.IsManualClip
            ? "📸 F9 MANUAL CLIP · FILM ROOM SNAPSHOT"
            : (isNegative ? "▲ BIGGEST RUN FUMBLE · ONE-CLICK SWING" : "★ BIGGEST CLUTCH TURN · ONE-CLICK SWING");
        heroLeft.AddChild(MakeLabel(heroEyebrow, 13, isNegative ? TextCrimson : TextSage, bold: true, outline: 1));

        HBoxContainer bigStatRow = MakeHBox(12);
        heroLeft.AddChild(bigStatRow);
        Label bigDelta = MakeLabel(
            FumbleCardFileHelper.FormatSignedPercent(moment.DeltaPwin, 1),
            68,
            isNegative ? TextCrimson : TextSage,
            bold: true,
            outline: 4);
        bigStatRow.AddChild(bigDelta);
        Label winProbWord = MakeLabel("WIN PROB", 24, TextCream, bold: true, outline: 2);
        winProbWord.SizeFlagsVertical = Control.SizeFlags.ShrinkEnd;
        bigStatRow.AddChild(winProbWord);

        VBoxContainer heroRight = MakeVBox(8);
        heroRight.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        heroRow.AddChild(heroRight);

        HBoxContainer transitionRow = MakeHBox(8);
        transitionRow.Alignment = BoxContainer.AlignmentMode.End;
        heroRight.AddChild(transitionRow);
        transitionRow.AddChild(MakeLabel(FumbleCardFileHelper.FormatPercent(moment.WinProbBefore, 1), 24, TextSage, bold: true, outline: 2));
        transitionRow.AddChild(MakeLabel("→", 22, TextMuted, bold: true, outline: 1));
        transitionRow.AddChild(MakeLabel(FumbleCardFileHelper.FormatPercent(moment.WinProbAfter, 1), 24, isNegative ? TextCrimson : TextSage, bold: true, outline: 2));

        PanelContainer encPill = MakePill(
            $"Floor {moment.Floor} · {FumbleCardFileHelper.FormatRomanAct(moment.Act)} · vs. {FallbackText(moment.EncounterName, "Spire Foe")}",
            PanelDeep, BorderSlate, TextCream, 14, padH: 14, padV: 6);
        encPill.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
        heroRight.AddChild(encPill);

        Label metaSub = MakeLabel(
            $"HP {moment.Hp}/{Math.Max(1, moment.MaxHp)}  ·  Turn {Math.Max(1, moment.Turn)}  ·  {moment.EnergyLeft} Energy Left",
            14, TextMuted, bold: false, outline: 1);
        metaSub.HorizontalAlignment = HorizontalAlignment.Right;
        heroRight.AddChild(metaSub);

        // 3. Full-Run Sparkline Panel
        PanelContainer chartBox = MakeFlatPanel(PanelDeep, BorderSlate, borderW: 1, radius: 14, padH: 20, padV: 16);
        body.AddChild(chartBox);
        VBoxContainer chartVbox = MakeVBox(10);
        chartBox.AddChild(chartVbox);

        HBoxContainer chartHeader = MakeHBox(12);
        chartVbox.AddChild(chartHeader);
        Label chartTitle = MakeLabel(
            $"FULL-RUN WIN PROBABILITY TRAJECTORY (FLOORS 1 → {Math.Max(1, payload.FinalFloor)})",
            14, TextBrass, bold: true, outline: 1);
        chartTitle.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        chartHeader.AddChild(chartTitle);
        chartHeader.AddChild(MakeLabel("● Clutch Peak", 13, TextSage, bold: false, outline: 1));
        chartHeader.AddChild(MakeLabel("● Fatal Fumble", 13, TextCrimson, bold: false, outline: 1));

        chartVbox.AddChild(BuildSparklineChart(
            payload.Trajectory,
            width: 760f,
            height: 224f,
            highlightFloor: moment.Floor,
            isVictoryMode: false,
            isVictoryRun: payload.IsVictory));

        // 4. Side-by-Side Played vs GM Pick
        HBoxContainer compareRow = MakeHBox(16);
        body.AddChild(compareRow);

        PanelContainer playedPanel = MakeFlatPanel(PanelCrimsonDeep, BorderCrimson, borderW: 1, radius: 12, padH: 18, padV: 16);
        playedPanel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        compareRow.AddChild(playedPanel);
        VBoxContainer playedBox = MakeVBox(8);
        playedPanel.AddChild(playedBox);

        HBoxContainer playedTop = MakeHBox(8);
        playedBox.AddChild(playedTop);
        Label playedTag = MakeLabel("✕ YOU PLAYED", 14, TextCrimson, bold: true, outline: 1);
        playedTag.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        playedTop.AddChild(playedTag);
        playedTop.AddChild(MakeLabel($"{Math.Max(0, moment.EnergyLeft)} ENERGY LEFT", 12, TextMuted, bold: true, outline: 1));

        playedBox.AddChild(MakeWrapLabel(FallbackText(moment.PlayedSummary, "Strike"), 24, TextCream, bold: true, outline: 2));
        playedBox.AddChild(MakeWrapLabel(
            FallbackText(moment.PlayedDetail, $"Left {moment.IncomingDamage} incoming damage unblocked."),
            14, TextMuted, bold: false, outline: 1));

        PanelContainer gmPanel = MakeFlatPanel(PanelSage, BorderSage, borderW: 1, radius: 12, padH: 18, padV: 16);
        gmPanel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        compareRow.AddChild(gmPanel);
        VBoxContainer gmBox = MakeVBox(8);
        gmPanel.AddChild(gmBox);

        HBoxContainer gmTop = MakeHBox(8);
        gmBox.AddChild(gmTop);
        Label gmTag = MakeLabel("★ GM PICK", 14, TextSage, bold: true, outline: 1);
        gmTag.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        gmTop.AddChild(gmTag);
        gmTop.AddChild(MakePill($"{FumbleCardFileHelper.FormatPercent(moment.GmConfidence, 0)} CONFIDENCE", PanelGoldOlive, BorderBrass, TextGold, 12, padH: 8, padV: 3));

        gmBox.AddChild(MakeWrapLabel(FallbackText(moment.GmPickSummary, "Defend + Bash"), 24, TextCream, bold: true, outline: 2));
        gmBox.AddChild(MakeWrapLabel(
            FallbackText(moment.GmPickDetail, "Preserved HP above next-turn lethal range."),
            14, new Color(0.84f, 0.92f, 0.87f, 0.85f), bold: false, outline: 1));

        // 5. Grounded WHY Box (with antique-gold left bar)
        PanelContainer whyOuter = MakeFlatPanel(PanelSlate, BorderSlate, borderW: 1, radius: 12, padH: 0, padV: 0);
        body.AddChild(whyOuter);
        HBoxContainer whySplit = MakeHBox(0);
        whyOuter.AddChild(whySplit);

        ColorRect goldBar = new ColorRect
        {
            Color = TextGold,
            CustomMinimumSize = new Vector2(6, 0),
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
        };
        whySplit.AddChild(goldBar);

        MarginContainer whyPad = MakeMargin(18, 14, 18, 14);
        whyPad.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        whySplit.AddChild(whyPad);
        VBoxContainer whyVbox = MakeVBox(6);
        whyPad.AddChild(whyVbox);
        whyVbox.AddChild(MakeLabel("◆ WHY SPIRENET FLAGGED THIS TURN", 13, TextGold, bold: true, outline: 1));
        whyVbox.AddChild(MakeWrapLabel(
            FallbackText(moment.GroundedWhy, "SpireNet flagged a sharp win-probability drop on this decision."),
            16, TextCream, bold: false, outline: 1));

        // 6. Bottom 4-KPI Strip
        HBoxContainer kpiRow = MakeHBox(12);
        body.AddChild(kpiRow);
        kpiRow.AddChild(MakeKpiTile(FumbleCardFileHelper.FormatPercent(payload.HostGmAgreement, 1), "GM AGREEMENT", TextGold));
        kpiRow.AddChild(MakeKpiTile(FumbleCardFileHelper.FormatPercent(payload.PeakWinProb, 1), "PEAK WIN PROB", TextSage));
        kpiRow.AddChild(MakeKpiTile(payload.ClutchTurnCount.ToString(CultureInfo.InvariantCulture), "CLUTCH TURNS", TextCream));
        kpiRow.AddChild(MakeKpiTile(payload.MajorFumbleCount.ToString(CultureInfo.InvariantCulture), "MAJOR FUMBLES", TextCrimson));

        // Spacer + Footer
        body.AddChild(MakeFlexSpacer());
        body.AddChild(MakeHairline(BorderBrassDim));
        string outcomeWord = payload.IsVictory ? "VICTORY" : "DEFEAT";
        body.AddChild(MakeFooterRow(
            $"SEED {FallbackText(payload.Seed, "UNKNOWN")}  ·  {FumbleCardFileHelper.FormatRomanAct(payload.Act).ToUpperInvariant()}  ·  {outcomeWord} FLOOR {payload.FinalFloor}",
            "◆ BOTTHESPIRE · SPIRENET"));

        return root;
    }

    // =========================================================================
    //  CONCEPT B (900x1200) — COLLECTIBLE STS2 CURSE CARD PLAQUE
    // =========================================================================
    private static Control BuildConceptB_CurseCard(FumbleCardPayload payload, FumbleMomentCard moment)
    {
        Control root = new Control
        {
            CustomMinimumSize = new Vector2(900, 1200),
            Size = new Vector2(900, 1200),
            ClipContents = true,
        };
        root.AddChild(new ColorRect { Color = CanvasDark, Size = new Vector2(900, 1200) });

        MarginContainer outerMargin = MakeMargin(42, 30, 42, 28);
        outerMargin.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        root.AddChild(outerMargin);

        VBoxContainer page = MakeVBox(18);
        outerMargin.AddChild(page);

        // Top subtle eyebrow row
        HBoxContainer eyebrowRow = MakeHBox(12);
        page.AddChild(eyebrowRow);
        Label eyebrow = MakeLabel("◆ SLAY THE SPIRE 2 · COLLECTIBLE FUMBLE PLAQUE", 14, TextBrass, bold: true, outline: 1);
        eyebrow.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        eyebrow.VerticalAlignment = VerticalAlignment.Center;
        eyebrowRow.AddChild(eyebrow);
        string modePill = payload.IsSolo
            ? $"1P SOLO · ASCENSION {payload.Ascension}"
            : $"{Math.Max(2, payload.SquadSize)}P CO-OP · ASCENSION {payload.Ascension}";
        eyebrowRow.AddChild(MakePill(modePill, PanelGoldOlive, BorderBrass, TextGold, 13, padH: 14, padV: 6));

        // Centered Ornate Curse Card Frame
        PanelContainer cardOuter = MakeFlatPanel(PanelCurseBody, BorderBrass, borderW: 4, radius: 26, padH: 22, padV: 22);
        cardOuter.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        page.AddChild(cardOuter);

        VBoxContainer cardVbox = MakeVBox(16);
        cardOuter.AddChild(cardVbox);

        // Card Top Header: Cost Orb (-42%) + Title Banner ("THE FUMBLE")
        HBoxContainer cardTop = MakeHBox(16);
        cardVbox.AddChild(cardTop);

        bool isClutch = moment.DeltaPwin > 0.01f;
        PanelContainer costOrb = MakeFlatPanel(
            isClutch ? PanelSage : new Color(0.55f, 0.14f, 0.14f, 1f),
            BorderGoldBright,
            borderW: 4,
            radius: 56,
            padH: 8,
            padV: 8);
        costOrb.CustomMinimumSize = new Vector2(112, 112);
        cardTop.AddChild(costOrb);

        VBoxContainer orbVbox = MakeVBox(0);
        orbVbox.Alignment = BoxContainer.AlignmentMode.Center;
        costOrb.AddChild(orbVbox);
        Label orbNum = MakeLabel(FumbleCardFileHelper.FormatSignedPercent(moment.DeltaPwin, 0), 34, TextCream, bold: true, outline: 3);
        orbNum.HorizontalAlignment = HorizontalAlignment.Center;
        orbVbox.AddChild(orbNum);
        Label orbSub = MakeLabel("WIN PROB", 11, TextGold, bold: true, outline: 1);
        orbSub.HorizontalAlignment = HorizontalAlignment.Center;
        orbVbox.AddChild(orbSub);

        PanelContainer titleBanner = MakeFlatPanel(PanelCurseInner, BorderBrass, borderW: 2, radius: 14, padH: 20, padV: 16);
        titleBanner.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        titleBanner.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        cardTop.AddChild(titleBanner);

        string cardName = moment.IsManualClip
            ? "THE CLIP"
            : (isClutch
                ? "THE CLUTCH"
                : (moment.IsBotReceiptMoment && !payload.IsSolo ? "THE BOT THROW" : "THE FUMBLE"));
        Label titleText = MakeLabel(cardName, 40, TextCream, bold: true, outline: 3);
        titleText.HorizontalAlignment = HorizontalAlignment.Center;
        titleBanner.AddChild(titleText);

        // Card Art Window (Captured screenshot or crisp illustrated board fallback)
        PanelContainer artFrame = MakeFlatPanel(PanelDeep, BorderBrass, borderW: 3, radius: 14, padH: 0, padV: 0);
        artFrame.CustomMinimumSize = new Vector2(0, 368);
        artFrame.ClipContents = true;
        cardVbox.AddChild(artFrame);

        Control artStage = BuildBoardArtStage(
            moment,
            width: 760f,
            height: 368f,
            showHandCompareStrip: true,
            showBotBadge: false,
            payload: payload);
        artFrame.AddChild(artStage);

        // Curse Type Pill
        HBoxContainer typeCenter = MakeHBox(0);
        typeCenter.Alignment = BoxContainer.AlignmentMode.Center;
        cardVbox.AddChild(typeCenter);
        string typeText = moment.IsManualClip
            ? "FILM ROOM · F9 SNAPSHOT"
            : (isClutch ? "SKILL · EXACT LETHAL" : "CURSE · INSTANT REGRET");
        typeCenter.AddChild(MakePill(typeText, PanelCurseInner, BorderBrass, TextCream, 15, padH: 24, padV: 7));

        // Deadpan Curse Flavor Plaque
        PanelContainer flavorBox = MakeFlatPanel(PanelCurseInner, BorderBrassDim, borderW: 1, radius: 14, padH: 24, padV: 22);
        flavorBox.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        cardVbox.AddChild(flavorBox);

        VBoxContainer flavorVbox = MakeVBox(14);
        flavorVbox.Alignment = BoxContainer.AlignmentMode.Center;
        flavorBox.AddChild(flavorVbox);

        string keywords = isClutch ? "INNATE. RETAIN. GRANDMASTER LINE." : "UNPLAYABLE. ETHEREAL. SELF-INFLICTED.";
        Label kwLbl = MakeLabel(keywords, 15, isClutch ? TextSage : TextPlum, bold: true, outline: 1);
        kwLbl.HorizontalAlignment = HorizontalAlignment.Center;
        flavorVbox.AddChild(kwLbl);

        string quote = !string.IsNullOrWhiteSpace(moment.CurseFlavorQuote)
            ? moment.CurseFlavorQuote
            : $"\"You played {FallbackText(moment.PlayedSummary, "Strike")}.\nSpireNet begged for {FallbackText(moment.GmPickSummary, "Defend")}.\"";
        Label quoteLbl = MakeWrapLabel(quote, 29, TextCream, bold: true, outline: 2);
        quoteLbl.HorizontalAlignment = HorizontalAlignment.Center;
        flavorVbox.AddChild(quoteLbl);

        string collapseLine = string.Format(
            CultureInfo.InvariantCulture,
            "Win Probability moved {0} → {1}  ·  {2} incoming dmg",
            FumbleCardFileHelper.FormatPercent(moment.WinProbBefore, 1),
            FumbleCardFileHelper.FormatPercent(moment.WinProbAfter, 1),
            moment.IncomingDamage);
        Label collapseLbl = MakeLabel(collapseLine, 15, TextMuted, bold: false, outline: 1);
        collapseLbl.HorizontalAlignment = HorizontalAlignment.Center;
        flavorVbox.AddChild(collapseLbl);

        // GM Counter-Play Strip
        PanelContainer counterStrip = MakeFlatPanel(PanelSage, BorderSage, borderW: 1, radius: 12, padH: 20, padV: 14);
        cardVbox.AddChild(counterStrip);

        HBoxContainer counterRow = MakeHBox(16);
        counterStrip.AddChild(counterRow);
        VBoxContainer counterLeft = MakeVBox(3);
        counterLeft.CustomMinimumSize = new Vector2(270, 0);
        counterRow.AddChild(counterLeft);
        counterLeft.AddChild(MakeLabel($"★ GM COUNTER-PLAY ({FumbleCardFileHelper.FormatPercent(moment.GmConfidence, 0)} CONF.)", 13, TextSage, bold: true, outline: 1));
        counterLeft.AddChild(MakeWrapLabel(FallbackText(moment.GmPickSummary, "Defend + Bash"), 22, TextCream, bold: true, outline: 2));

        Label counterRight = MakeWrapLabel(
            FallbackText(moment.GmPickDetail, moment.GroundedWhy),
            14, new Color(0.84f, 0.92f, 0.87f, 0.88f), bold: false, outline: 1);
        counterRight.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        counterRight.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        counterRow.AddChild(counterRight);

        // Page Footer
        string runKind = payload.IsSolo ? "SOLO RUN" : $"{Math.Max(2, payload.SquadSize)}P CO-OP";
        page.AddChild(MakeFooterRow(
            $"{FormatCharUpper(payload.HostCharacterId)}  ·  {runKind}  ·  SEED {FallbackText(payload.Seed, "UNKNOWN")}",
            "◆ BOTTHESPIRE · FILM ROOM"));

        return root;
    }

    // =========================================================================
    //  CONCEPT C (900x1200) — CO-OP BOT CRIME RECEIPT
    // =========================================================================
    private static Control BuildConceptC_BotReceipt(FumbleCardPayload payload, FumbleMomentCard moment)
    {
        (Control root, VBoxContainer body) = CreateCardShell(900, 1200, CanvasDark, CanvasInner, BorderBrass, outerPad: 22, innerPad: 24);

        FumbleWpaBar? fallbackAi = payload.SeatWpas?.FirstOrDefault(w => w != null && w.IsAi);
        string botName = FallbackText(moment.OffendingBotName, fallbackAi?.DisplayName ?? "Stargazer");
        string botChar = FallbackText(moment.OffendingBotCharacterId, fallbackAi?.CharacterId ?? "REGENT");
        string botSoul = FallbackText(moment.OffendingBotSoul, fallbackAi?.SoulTag ?? "Chaos Engine");
        int botTilt = moment.BotTiltPercent ?? 94;

        // 1. Evidence Polaroid Frame (screenshot + crimson BOT CRIME RECEIPT stamp + Offender Identity Bar)
        PanelContainer polaroid = MakeFlatPanel(PanelDeep, BorderBrass, borderW: 2, radius: 16, padH: 0, padV: 0);
        polaroid.CustomMinimumSize = new Vector2(0, 446);
        polaroid.ClipContents = true;
        body.AddChild(polaroid);

        Control polaroidCanvas = new Control
        {
            CustomMinimumSize = new Vector2(800, 446),
            Size = new Vector2(800, 446),
            ClipContents = true,
        };
        polaroid.AddChild(polaroidCanvas);

        // Background screenshot or illustrated co-op combat evidence scene
        Control evidenceArt = BuildBoardArtStage(
            moment,
            width: 800f,
            height: 446f,
            showHandCompareStrip: false,
            showBotBadge: true,
            payload: payload);
        polaroidCanvas.AddChild(evidenceArt);

        // Top Overlay Strip: Polarity-matched Stamp + Co-op Pill
        FumbleDeltaTone momentTone = moment.IsManualClip
            ? FumbleDeltaTone.Neutral
            : FumbleCardFileHelper.ClassifyDeltaTone(moment.DeltaPwin);
        (Color toneBg, Color toneDeepBg, Color toneBorder, Color toneText) = ResolveToneColors(momentTone);

        MarginContainer topOverlayPad = MakeMargin(18, 16, 18, 0);
        topOverlayPad.SetAnchorsPreset(Control.LayoutPreset.TopWide);
        polaroidCanvas.AddChild(topOverlayPad);

        HBoxContainer stampRow = MakeHBox(12);
        topOverlayPad.AddChild(stampRow);
        PanelContainer crimeStamp = MakeFlatPanel(toneBg, toneBorder, borderW: 2, radius: 10, padH: 16, padV: 8);
        stampRow.AddChild(crimeStamp);
        crimeStamp.AddChild(MakeLabel(FumbleCardFileHelper.GetBotReceiptStampText(moment), 16, TextCream, bold: true, outline: 2));

        stampRow.AddChild(MakeFlexSpacerH());
        stampRow.AddChild(MakePill(
            $"{Math.Max(2, payload.SquadSize)}P CO-OP · A{payload.Ascension}",
            new Color(0.08f, 0.13f, 0.15f, 0.92f), BorderBrass, TextGold, 14, padH: 14, padV: 8));

        // Bottom Floating Offender Identity Bar
        MarginContainer botIdMargin = MakeMargin(18, 0, 18, 16);
        botIdMargin.SetAnchorsPreset(Control.LayoutPreset.BottomWide);
        botIdMargin.OffsetTop = -98;
        polaroidCanvas.AddChild(botIdMargin);

        PanelContainer offenderBar = MakeFlatPanel(new Color(0.08f, 0.11f, 0.14f, 0.94f), BorderBrass, borderW: 2, radius: 12, padH: 16, padV: 12);
        botIdMargin.AddChild(offenderBar);

        HBoxContainer offenderRow = MakeHBox(14);
        offenderBar.AddChild(offenderRow);

        // Character portrait or monogram emblem
        Texture2D? botIcon = Sts2Theme.GetCharacterIcon(botChar);
        if (botIcon != null)
        {
            PanelContainer iconFrame = MakeFlatPanel(PanelGoldOlive, BorderGoldBright, borderW: 2, radius: 26, padH: 6, padV: 6);
            iconFrame.CustomMinimumSize = new Vector2(52, 52);
            iconFrame.AddChild(new TextureRect
            {
                Texture = botIcon,
                CustomMinimumSize = new Vector2(38, 38),
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            });
            offenderRow.AddChild(iconFrame);
        }
        else
        {
            offenderRow.AddChild(MakeEmblemBadge("✦", PanelGoldOlive, BorderGoldBright, TextGold, sizePx: 52, fontSize: 24));
        }

        VBoxContainer botInfo = MakeVBox(3, expandH: true);
        botInfo.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        offenderRow.AddChild(botInfo);

        HBoxContainer botNameRow = MakeHBox(8);
        botInfo.AddChild(botNameRow);
        botNameRow.AddChild(MakeLabel(botName, 22, TextGold, bold: true, outline: 2));
        Label charTag = MakeLabel($"({FormatCharTitle(botChar)} AI)", 16, TextMuted, bold: false, outline: 1);
        charTag.SizeFlagsVertical = Control.SizeFlags.ShrinkEnd;
        botNameRow.AddChild(charTag);

        botInfo.AddChild(MakeLabel(
            $"Soul: {botSoul} · {FumbleCardFileHelper.FormatRomanAct(moment.Act)} · vs. {FallbackText(moment.EncounterName, "Spire Foe")}",
            14, TextCream, bold: false, outline: 1));

        (string badgeTitle, string badgeValue) = FumbleCardFileHelper.GetBotCornerBadge(moment, botTilt);
        PanelContainer tiltBadge = MakeFlatPanel(toneDeepBg, toneBorder, borderW: 2, radius: 10, padH: 14, padV: 6);
        tiltBadge.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        offenderRow.AddChild(tiltBadge);
        VBoxContainer tiltVbox = MakeVBox(0);
        tiltBadge.AddChild(tiltVbox);
        Label tiltLbl = MakeLabel(badgeTitle, 11, toneText, bold: true, outline: 1);
        tiltLbl.HorizontalAlignment = HorizontalAlignment.Center;
        tiltVbox.AddChild(tiltLbl);
        Label tiltVal = MakeLabel(badgeValue, 22, TextCream, bold: true, outline: 2);
        tiltVal.HorizontalAlignment = HorizontalAlignment.Center;
        tiltVbox.AddChild(tiltVal);

        // 2. Squad Win Probability Impact Bar (polarity-consistent colors + clear 1-line legend)
        PanelContainer impactPanel = MakeFlatPanel(PanelSlate, BorderSlate, borderW: 1, radius: 12, padH: 20, padV: 14);
        body.AddChild(impactPanel);
        VBoxContainer impactVbox = MakeVBox(8);
        impactPanel.AddChild(impactVbox);

        HBoxContainer impactHeader = MakeHBox(10);
        impactVbox.AddChild(impactHeader);
        Label impTitle = MakeLabel(FumbleCardFileHelper.GetBotReceiptHeaderTitle(), 14, TextMuted, bold: true, outline: 1);
        impTitle.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        impactHeader.AddChild(impTitle);
        impactHeader.AddChild(MakeLabel(
            $"{FumbleCardFileHelper.FormatPercent(moment.WinProbBefore, 1)} → {FumbleCardFileHelper.FormatPercent(moment.WinProbAfter, 1)}",
            18, TextCream, bold: true, outline: 2));
        impactHeader.AddChild(MakeLabel(
            $"({FumbleCardFileHelper.FormatSignedPercent(moment.DeltaPwin, 1)})",
            18, toneText, bold: true, outline: 2));

        impactVbox.AddChild(MakeLabel(
            FumbleCardFileHelper.GetReceiptLegendText(),
            12, TextDim, bold: false, outline: 0));

        impactVbox.AddChild(BuildPwinDropBar(moment.WinProbBefore, moment.WinProbAfter, width: 760f, height: 18f));

        HBoxContainer impactFoot = MakeHBox(12);
        impactVbox.AddChild(impactFoot);
        Label gmWas = MakeLabel(
            $"★ GM Pick was: {FallbackText(moment.GmPickSummary, "Fairy Potion → Host")} ({FumbleCardFileHelper.FormatPercent(moment.GmConfidence, 0)} conf.)",
            14, TextSage, bold: true, outline: 1);
        gmWas.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        impactFoot.AddChild(gmWas);
        impactFoot.AddChild(MakeLabel(FallbackText(moment.PlayedSummary, "Bot Held Potion & Ended Turn"), 14, toneText, bold: false, outline: 1));

        // 3. Verbatim Squad Chat Log Receipt
        PanelContainer chatPanel = MakeFlatPanel(PanelDeep, BorderSlate, borderW: 1, radius: 14, padH: 20, padV: 16);
        chatPanel.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        body.AddChild(chatPanel);
        VBoxContainer chatVbox = MakeVBox(12);
        chatPanel.AddChild(chatVbox);

        HBoxContainer chatHeader = MakeHBox(10);
        chatVbox.AddChild(chatHeader);
        Label chatTitle = MakeLabel(
            $"VERBATIM SQUAD LOG  ·  FLOOR {moment.Floor}  ·  TURN {Math.Max(1, moment.Turn)}",
            13, TextMuted, bold: true, outline: 1);
        chatTitle.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        chatHeader.AddChild(chatTitle);
        chatHeader.AddChild(MakeLabel("AUTO-CAPTURED  ·  NO VIDEO NEEDED", 12, TextDim, bold: true, outline: 1));
        chatVbox.AddChild(MakeHairline(BorderSlate));

        IReadOnlyList<FumbleChatEntry> chatLines = moment.RecentChat.Count > 0
            ? moment.RecentChat
            : new List<FumbleChatEntry>
            {
                new FumbleChatEntry("YOU (HOST)", "00:41", "need block here", isBot: false),
                new FumbleChatEntry($"{botName.ToUpperInvariant()} ({botSoul.ToUpperInvariant()})", "00:42", "trust the vision", isBot: true),
            };

        int maxLines = Math.Min(4, chatLines.Count);
        for (int i = 0; i < maxLines; i++)
        {
            chatVbox.AddChild(BuildChatBubbleRow(chatLines[i]));
        }

        chatVbox.AddChild(MakeFlexSpacer());

        // Bottom-left polarity-matched stamp inside chat receipt
        HBoxContainer stampBottom = MakeHBox(0);
        chatVbox.AddChild(stampBottom);
        PanelContainer certStamp = MakeFlatPanel(toneDeepBg, toneBorder, borderW: 2, radius: 6, padH: 16, padV: 7);
        certStamp.RotationDegrees = -3.5f;
        certStamp.AddChild(MakeLabel(FumbleCardFileHelper.GetBotCertificateLabel(moment), 15, toneText, bold: true, outline: 1));
        stampBottom.AddChild(certStamp);

        // Footer
        body.AddChild(MakeHairline(BorderBrassDim));
        body.AddChild(MakeFooterRow(
            $"SEED {FallbackText(payload.Seed, "UNKNOWN")}  ·  CO-OP {Math.Max(2, payload.SquadSize)}P  ·  FLOOR {moment.Floor}",
            "◆ BOTTHESPIRE · BOT RECEIPTS"));

        return root;
    }

    // =========================================================================
    //  CONCEPT D (1280x720 LANDSCAPE) — 3-ACT RUN AUTOPSY & WPA / SOLO BREAKDOWN
    // =========================================================================
    private static Control BuildConceptD_WideAutopsy(FumbleCardPayload payload, FumbleMomentCard moment)
    {
        (Control root, VBoxContainer body) = CreateCardShell(1280, 720, CanvasDark, CanvasInner, BorderBrass, outerPad: 16, innerPad: 20);

        // 1. Header Row
        HBoxContainer header = MakeHBox(12);
        body.AddChild(header);

        header.AddChild(MakeEmblemBadge("◈", PanelGoldOlive, BorderGoldBright, TextGold, sizePx: 44, fontSize: 22));

        VBoxContainer titleCol = MakeVBox(1, expandH: true);
        header.AddChild(titleCol);
        string mainTitle = payload.IsSolo ? "3-ACT SOLO RUN AUTOPSY" : "3-ACT RUN AUTOPSY & SQUAD WPA";
        string subTitle = payload.IsSolo
            ? "SLAY THE SPIRE 2 · 1P SOLO RUN TELEMETRY · AUTO-CAPTURED FILM ROOM"
            : $"SLAY THE SPIRE 2 · {Math.Max(2, payload.SquadSize)}P CO-OP SQUAD TELEMETRY · AUTO-CAPTURED FILM ROOM";
        titleCol.AddChild(MakeLabel(mainTitle, 25, TextGold, bold: true, outline: 3));
        titleCol.AddChild(MakeLabel(subTitle, 12, TextMuted, bold: true, outline: 1));

        HBoxContainer pills = MakeHBox(8);
        pills.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        header.AddChild(pills);
        string modeTag = payload.IsSolo ? $"1P SOLO · A{payload.Ascension}" : $"{Math.Max(2, payload.SquadSize)}P CO-OP · A{payload.Ascension}";
        pills.AddChild(MakePill(modeTag, PanelSlate, BorderSlate, TextCream, 13, padH: 12, padV: 6));
        string outcomePill = payload.IsVictory ? $"VICTORY · FLOOR {payload.FinalFloor}" : $"DEFEAT · FLOOR {payload.FinalFloor}";
        pills.AddChild(MakePill(
            outcomePill,
            payload.IsVictory ? PanelSage : PanelCrimson,
            payload.IsVictory ? BorderSage : BorderCrimson,
            payload.IsVictory ? TextSage : TextCrimson,
            13, padH: 12, padV: 6));
        pills.AddChild(MakePill($"SEED {ShortSeed(payload.Seed)}", PanelDeep, BorderSlate, TextMuted, 13, padH: 12, padV: 6));

        body.AddChild(MakeHairline(BorderBrassDim));

        // 2. Main 2-Column Split
        HBoxContainer split = MakeHBox(16);
        split.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        body.AddChild(split);

        // LEFT COLUMN (730px): Full-Run Win Prob Curve + Bottom WPA (Co-op) OR Solo Turn Quality (1P Solo)
        VBoxContainer leftCol = MakeVBox(14);
        leftCol.CustomMinimumSize = new Vector2(736, 0);
        leftCol.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        split.AddChild(leftCol);

        // Top-Left: Full-Run Win Probability Curve
        PanelContainer curvePanel = MakeFlatPanel(PanelDeep, BorderSlate, borderW: 1, radius: 12, padH: 16, padV: 12);
        curvePanel.CustomMinimumSize = new Vector2(0, 294);
        leftCol.AddChild(curvePanel);
        VBoxContainer curveVbox = MakeVBox(8);
        curvePanel.AddChild(curveVbox);

        HBoxContainer curveHead = MakeHBox(8);
        curveVbox.AddChild(curveHead);
        Label cTitle = MakeLabel(
            $"FULL-RUN WIN PROBABILITY CURVE (FLOORS 1 → {Math.Max(1, payload.FinalFloor)})",
            13, TextBrass, bold: true, outline: 1);
        cTitle.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        curveHead.AddChild(cTitle);
        int flaggedCount = Math.Max(1, payload.Trajectory.Count(p => !string.IsNullOrWhiteSpace(p.CalloutLabel)));
        curveHead.AddChild(MakeLabel($"{flaggedCount} Key Turning Points Flagged", 12, TextMuted, bold: false, outline: 1));

        curveVbox.AddChild(BuildSparklineChart(
            payload.Trajectory,
            width: 702f,
            height: 238f,
            highlightFloor: moment.Floor,
            isVictoryMode: payload.IsVictory,
            isVictoryRun: payload.IsVictory));

        // Bottom-Left: Co-op Diverging WPA OR 1P Solo Turn Quality Breakdown (ZERO bot clutter!)
        PanelContainer bottomLeftPanel = MakeFlatPanel(PanelDeep, BorderSlate, borderW: 1, radius: 12, padH: 16, padV: 12);
        bottomLeftPanel.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        leftCol.AddChild(bottomLeftPanel);

        if (payload.IsSolo)
        {
            bottomLeftPanel.AddChild(BuildSoloTurnQualitySection(payload));
        }
        else
        {
            bottomLeftPanel.AddChild(BuildCoopWpaSection(payload));
        }

        // RIGHT COLUMN (448px): Zoomed Fatal Fumble / Turning Point Panel
        FumbleDeltaTone zoomTone = FumbleCardFileHelper.ClassifyDeltaTone(moment.DeltaPwin);
        (_, Color zoomPanelBg, Color zoomBorder, Color zoomText) = ResolveToneColors(zoomTone);
        PanelContainer rightPanel = MakeFlatPanel(zoomPanelBg, zoomBorder, borderW: 2, radius: 14, padH: 18, padV: 14);
        rightPanel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        rightPanel.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        split.AddChild(rightPanel);

        VBoxContainer rightVbox = MakeVBox(12);
        rightPanel.AddChild(rightVbox);

        HBoxContainer zoomHead = MakeHBox(10);
        rightVbox.AddChild(zoomHead);
        VBoxContainer zoomTitleCol = MakeVBox(2, expandH: true);
        zoomHead.AddChild(zoomTitleCol);
        string zoomTag = zoomTone == FumbleDeltaTone.Negative
            ? $"◆ ZOOMED FATAL FUMBLE · FLOOR {moment.Floor}"
            : (zoomTone == FumbleDeltaTone.Positive
                ? $"★ ZOOMED CLUTCH MOMENT · FLOOR {moment.Floor}"
                : $"ⓘ ZOOMED SNAPSHOT · FLOOR {moment.Floor}");
        zoomTitleCol.AddChild(MakeLabel(zoomTag, 12, zoomText, bold: true, outline: 1));
        zoomTitleCol.AddChild(MakeWrapLabel(
            $"{FumbleCardFileHelper.FormatRomanAct(moment.Act)} vs. {FallbackText(moment.EncounterName, "Spire Foe")}",
            22, TextCream, bold: true, outline: 2));

        PanelContainer deltaChip = MakeFlatPanel(
            zoomTone == FumbleDeltaTone.Negative
                ? new Color(0.56f, 0.16f, 0.16f, 1f)
                : (zoomTone == FumbleDeltaTone.Positive ? PanelSage : PanelSlate),
            zoomBorder,
            borderW: 2, radius: 10, padH: 14, padV: 8);
        deltaChip.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        deltaChip.AddChild(MakeLabel(FumbleCardFileHelper.FormatSignedPercent(moment.DeltaPwin, 1), 22, TextCream, bold: true, outline: 2));
        zoomHead.AddChild(deltaChip);

        // Board Preview Window
        PanelContainer cropFrame = MakeFlatPanel(PanelDeep, BorderBrassDim, borderW: 1, radius: 10, padH: 0, padV: 0);
        cropFrame.CustomMinimumSize = new Vector2(0, 198);
        cropFrame.ClipContents = true;
        rightVbox.AddChild(cropFrame);
        cropFrame.AddChild(BuildBoardArtStage(
            moment,
            width: 416f,
            height: 198f,
            showHandCompareStrip: false,
            showBotBadge: false,
            payload: payload,
            compactCaption: true));

        // Compact Played / GM Pick rows
        rightVbox.AddChild(MakeCompactCompareBar("✕ PLAYED", FallbackText(moment.PlayedSummary, "Strike"), PanelCrimson, BorderCrimson, TextCrimson));
        rightVbox.AddChild(MakeCompactCompareBar(
            $"★ GM PICK ({FumbleCardFileHelper.FormatPercent(moment.GmConfidence, 0)})",
            FallbackText(moment.GmPickSummary, "Defend + Bash"),
            PanelSage, BorderSage, TextSage));

        // Grounded WHY strip with left gold bar
        HBoxContainer whyRow = MakeHBox(10);
        whyRow.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        rightVbox.AddChild(whyRow);
        whyRow.AddChild(new ColorRect { Color = TextGold, CustomMinimumSize = new Vector2(4, 0), SizeFlagsVertical = Control.SizeFlags.ExpandFill });
        Label whyText = MakeWrapLabel($"WHY: {FallbackText(moment.GroundedWhy, "Critical win-probability swing.")}", 14, TextCream, bold: false, outline: 1);
        whyText.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        whyRow.AddChild(whyText);

        // Footer
        body.AddChild(MakeHairline(BorderBrassDim));
        string footLeft = payload.IsSolo
            ? $"1P SOLO RUN  ·  {FormatCharUpper(payload.HostCharacterId)}  ·  {payload.RunDurationText}  ·  PRESS F9 MID-RUN TO CLIP ANY TURN"
            : $"{Math.Max(2, payload.SquadSize)}P CO-OP SQUAD  ·  {FormatCharUpper(payload.HostCharacterId)} (HOST) + {Math.Max(1, payload.SquadSize - 1)} AI  ·  {payload.RunDurationText}  ·  PRESS F9 MID-RUN TO CLIP ANY TURN";
        body.AddChild(MakeFooterRow(footLeft, "◆ BOTTHESPIRE · SPIRENET"));

        return root;
    }

    // =========================================================================
    //  CONCEPT E (900x1200) — VICTORY FLEX / CARRIED THE CHAOS TROPHY CARD
    // =========================================================================
    private static Control BuildConceptE_CarryTrophy(FumbleCardPayload payload)
    {
        (Control root, VBoxContainer body) = CreateCardShell(900, 1200, CanvasVictory, CanvasVictoryInner, BorderGoldBright, outerPad: 22, innerPad: 26);

        int botCount = Math.Max(1, payload.SeatWpas.Count(w => w.IsAi));

        // 1. Header Row
        HBoxContainer header = MakeHBox(14);
        body.AddChild(header);
        header.AddChild(MakeEmblemBadge("🏆", PanelGoldOlive, BorderGoldBright, TextGold, sizePx: 54, fontSize: 24));

        VBoxContainer titleCol = MakeVBox(2, expandH: true);
        header.AddChild(titleCol);
        string eyebrow = payload.IsSolo
            ? "1P SOLO VICTORY FLEX · GRANDMASTER EXECUTION"
            : $"{Math.Max(2, payload.SquadSize)}P CO-OP VICTORY FLEX · 1 HUMAN + {botCount} CHAOS BOTS";
        string trophyTitle = payload.IsSolo
            ? "CLUTCH SPIRE VICTORY"
            : $"CARRIED {botCount} CHAOS ENGINE{(botCount == 1 ? "" : "S")}";
        titleCol.AddChild(MakeLabel(eyebrow, 13, TextSage, bold: true, outline: 1));
        titleCol.AddChild(MakeLabel(trophyTitle, 29, TextGold, bold: true, outline: 3));

        PanelContainer victoryPill = MakeFlatPanel(PanelSage, BorderSage, borderW: 2, radius: 10, padH: 14, padV: 8);
        victoryPill.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        VBoxContainer vpCol = MakeVBox(1);
        victoryPill.AddChild(vpCol);
        Label vTop = MakeLabel(payload.Ascension > 0 ? $"A{payload.Ascension} VICTORY" : "VICTORY", 15, TextSage, bold: true, outline: 1);
        vTop.HorizontalAlignment = HorizontalAlignment.Center;
        vpCol.AddChild(vTop);
        Label vSub = MakeLabel($"ACT {Math.Max(3, payload.Act)} · FLOOR {payload.FinalFloor} CLEARED", 11, TextCream, bold: false, outline: 1);
        vSub.HorizontalAlignment = HorizontalAlignment.Center;
        vpCol.AddChild(vSub);
        header.AddChild(victoryPill);

        body.AddChild(MakeHairline(BorderBrassDim));

        // 2. Hero Victory Flex Box
        PanelContainer heroBox = MakeFlatPanel(PanelGoldOlive, BorderBrass, borderW: 2, radius: 16, padH: 26, padV: 22);
        body.AddChild(heroBox);
        HBoxContainer heroRow = MakeHBox(18);
        heroBox.AddChild(heroRow);

        VBoxContainer heroLeft = MakeVBox(6, expandH: true);
        heroRow.AddChild(heroLeft);
        if (payload.IsSolo)
        {
            heroLeft.AddChild(MakeLabel("◆ CLUTCH TURNS EXECUTED", 14, TextSage, bold: true, outline: 1));
            heroLeft.AddChild(MakeLabel($"{Math.Max(1, payload.ClutchTurnCount)} CLUTCH SAVES", 54, TextGold, bold: true, outline: 4));
            heroLeft.AddChild(MakeLabel(
                $"LOWEST HP SURVIVED: {Math.Max(1, payload.SoloTurnQuality.LowestHpSurvived)} HP · STILL WON",
                14, TextCream, bold: true, outline: 1));
        }
        else
        {
            float botThrow = payload.CumulativeBotThrowOvercome < 0f
                ? payload.CumulativeBotThrowOvercome
                : -MathF.Abs(payload.SeatWpas.Where(w => w.IsAi && w.WpaDelta < 0f).Sum(w => w.WpaDelta));
            if (MathF.Abs(botThrow) < 0.01f) botThrow = -0.45f;
            heroLeft.AddChild(MakeLabel("◆ CUMULATIVE BOT THROW OVERCOME", 14, TextSage, bold: true, outline: 1));
            heroLeft.AddChild(MakeLabel(FumbleCardFileHelper.FormatSignedPercent(botThrow, 1), 66, TextGold, bold: true, outline: 4));
            heroLeft.AddChild(MakeLabel("CLIFF THROWS SURVIVED · STILL WON", 15, TextCream, bold: true, outline: 1));
        }

        PanelContainer gmTile = MakeFlatPanel(new Color(0.07f, 0.14f, 0.11f, 0.94f), BorderSage, borderW: 2, radius: 14, padH: 20, padV: 14);
        gmTile.CustomMinimumSize = new Vector2(216, 0);
        gmTile.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        heroRow.AddChild(gmTile);

        VBoxContainer gmVbox = MakeVBox(6);
        gmVbox.Alignment = BoxContainer.AlignmentMode.Center;
        gmTile.AddChild(gmVbox);
        Label gmVal = MakeLabel(FumbleCardFileHelper.FormatPercent(payload.HostGmAgreement, 1), 40, TextSage, bold: true, outline: 3);
        gmVal.HorizontalAlignment = HorizontalAlignment.Center;
        gmVbox.AddChild(gmVal);
        Label gmSub = MakeLabel("YOUR GM AGREEMENT", 12, TextCream, bold: true, outline: 1);
        gmSub.HorizontalAlignment = HorizontalAlignment.Center;
        gmVbox.AddChild(gmSub);
        PanelContainer gradePill = MakePill($"CARRY GRADE: {FallbackText(payload.CarryGrade, "S+")}", PanelGoldOlive, BorderGoldBright, TextGold, 13, padH: 14, padV: 5);
        gradePill.SizeFlagsHorizontal = Control.SizeFlags.ShrinkCenter;
        gmVbox.AddChild(gradePill);

        // 3. Rollercoaster to 100% Sparkline
        PanelContainer chartBox = MakeFlatPanel(new Color(0.055f, 0.102f, 0.086f, 1f), BorderSage * new Color(1, 1, 1, 0.55f), borderW: 1, radius: 14, padH: 20, padV: 16);
        body.AddChild(chartBox);
        VBoxContainer chartVbox = MakeVBox(10);
        chartBox.AddChild(chartVbox);

        HBoxContainer chartHead = MakeHBox(12);
        chartVbox.AddChild(chartHead);
        Label cTitle = MakeLabel(
            $"THE ROLLERCOASTER TO 100% (FLOORS 1 → {Math.Max(1, payload.FinalFloor)})",
            14, TextGold, bold: true, outline: 1);
        cTitle.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        chartHead.AddChild(cTitle);
        chartHead.AddChild(MakeLabel("— Your Carry Climbs", 13, TextSage, bold: false, outline: 1));
        chartHead.AddChild(MakeLabel(payload.IsSolo ? "— Close Calls" : "— Chaos Bot Cliffs", 13, TextCrimson, bold: false, outline: 1));

        chartVbox.AddChild(BuildSparklineChart(
            payload.Trajectory,
            width: 760f,
            height: 230f,
            highlightFloor: payload.FinalFloor,
            isVictoryMode: true,
            isVictoryRun: true));

        // 4. Bottom 3-Row Showcase (Co-op Offending Bots OR Solo Top Clutch Turns — zero bot clutter in Solo!)
        HBoxContainer sectionHead = MakeHBox(10);
        body.AddChild(sectionHead);
        Label sLeft = MakeLabel(
            payload.IsSolo
                ? "YOUR TOP CLUTCH MOMENTS OF THE RUN"
                : $"THE {botCount} CHAOS BOT{(botCount == 1 ? "" : "S")} YOU DRAGGED ACROSS THE FINISH LINE",
            14, TextGold, bold: true, outline: 1);
        sLeft.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        sectionHead.AddChild(sLeft);
        sectionHead.AddChild(MakeLabel(
            payload.IsSolo ? "WIN PROB SWINGS" : FumbleCardFileHelper.GetBotReceiptWpaSectionLabel(),
            13, payload.IsSolo ? TextSage : TextGold, bold: true, outline: 1));

        VBoxContainer rowsBox = MakeVBox(12);
        body.AddChild(rowsBox);

        if (payload.IsSolo)
        {
            var soloHighlights = payload.Moments.Take(3).ToList();
            if (soloHighlights.Count == 0)
            {
                rowsBox.AddChild(BuildSoloClutchRow("F17", "Act I Boss", "Exact lethal setup with Shrug It Off+ → Impervious.", +0.216f));
            }
            else
            {
                foreach (FumbleMomentCard m in soloHighlights)
                {
                    rowsBox.AddChild(BuildSoloClutchRow(
                        $"F{m.Floor}",
                        FallbackText(m.EncounterName, "Spire Combat"),
                        FallbackText(m.GmPickDetail, m.GroundedWhy),
                        m.DeltaPwin));
                }
            }
        }
        else
        {
            var offenders = payload.SeatWpas
                .Where(w => w.IsAi)
                .OrderBy(w => w.WpaDelta)
                .Take(3)
                .ToList();

            if (offenders.Count == 0)
            {
                offenders.Add(new FumbleWpaBar
                {
                    DisplayName = "Stargazer",
                    SoulTag = "CHAOS ENGINE",
                    WorstCrimeQuote = "\"Held Fairy Potion through Act II Boss.\"",
                    WpaDelta = -0.35f,
                });
            }

            foreach (FumbleWpaBar bot in offenders)
            {
                rowsBox.AddChild(BuildOffenderBotRow(bot));
            }
        }

        // Footer
        body.AddChild(MakeFlexSpacer());
        body.AddChild(MakeHairline(BorderBrassDim));
        string footLeft = payload.IsSolo
            ? $"SEED {FallbackText(payload.Seed, "UNKNOWN")}  ·  {FormatCharUpper(payload.HostCharacterId)} (1P SOLO)  ·  {payload.RunDurationText}"
            : $"SEED {FallbackText(payload.Seed, "UNKNOWN")}  ·  {FormatCharUpper(payload.HostCharacterId)} (HOST) + {botCount} AI  ·  {payload.RunDurationText}";
        body.AddChild(MakeFooterRow(footLeft, "◆ BOTTHESPIRE · CARRY TROPHY"));

        return root;
    }

    // =========================================================================
    //  SPARKLINE (Line2D + Polygon2D + Cliff Pins) & VISUAL PRIMITIVES
    // =========================================================================
    private static Control BuildSparklineChart(
        IReadOnlyList<FumbleSparkPoint> rawPoints,
        float width,
        float height,
        int highlightFloor,
        bool isVictoryMode,
        bool isVictoryRun)
    {
        Control canvas = new Control
        {
            CustomMinimumSize = new Vector2(width, height),
            Size = new Vector2(width, height),
            ClipContents = true,
        };

        float padL = 48f;
        float padR = 22f;
        float padT = 22f;
        float padB = 30f;
        float plotW = Math.Max(80f, width - padL - padR);
        float plotH = Math.Max(60f, height - padT - padB);

        // Horizontal Y-axis gridlines (0%, 25%, 50%, 75%, 100%)
        for (int i = 0; i <= 4; i++)
        {
            float frac = i * 0.25f;
            float y = padT + plotH * (1f - frac);
            canvas.AddChild(new ColorRect
            {
                Color = i == 0 ? AxisLineColor : GridLineColor,
                Position = new Vector2(padL, y),
                Size = new Vector2(plotW, 1f),
            });

            Label yLbl = MakeLabel($"{(int)(frac * 100)}%", 11, TextDim, bold: false, outline: 0);
            yLbl.Position = new Vector2(2f, y - 8f);
            yLbl.CustomMinimumSize = new Vector2(40f, 16f);
            yLbl.HorizontalAlignment = HorizontalAlignment.Right;
            canvas.AddChild(yLbl);
        }

        // Act I / II / III X-axis labels
        AddAxisText(canvas, "F1", padL, padT + plotH + 8f, TextDim, HorizontalAlignment.Left);
        AddAxisText(canvas, "ACT I", padL + plotW * 0.16f, padT + plotH + 8f, TextDim, HorizontalAlignment.Center);
        AddAxisText(canvas, "ACT II", padL + plotW * 0.50f, padT + plotH + 8f, TextDim, HorizontalAlignment.Center);
        AddAxisText(canvas, "ACT III", padL + plotW * 0.80f, padT + plotH + 8f, TextDim, HorizontalAlignment.Center);
        AddAxisText(canvas, isVictoryRun ? "VICTORY" : "DEFEAT", padL + plotW - 58f, padT + plotH + 8f, isVictoryRun ? TextGold : TextCrimson, HorizontalAlignment.Right);

        var pts = (rawPoints != null && rawPoints.Count >= 2)
            ? rawPoints
            : new List<FumbleSparkPoint>
            {
                new FumbleSparkPoint(1, 1, 0.50f),
                new FumbleSparkPoint(15, 1, 0.72f),
                new FumbleSparkPoint(24, 2, 0.32f, -0.40f, 0, "fumble", "-40%"),
                new FumbleSparkPoint(48, 3, isVictoryRun ? 1.0f : 0.0f),
            };

        int minFloor = pts.Min(p => p.Floor);
        int maxFloor = Math.Max(minFloor + 1, pts.Max(p => p.Floor));

        Vector2[] coords = new Vector2[pts.Count];
        for (int i = 0; i < pts.Count; i++)
        {
            float tx = (pts[i].Floor - minFloor) / (float)(maxFloor - minFloor);
            float ty = Math.Clamp(pts[i].WinProb, 0f, 1f);
            coords[i] = new Vector2(padL + tx * plotW, padT + (1f - ty) * plotH);
        }

        // Area fill under the full trajectory (translucent sage)
        var polyPts = new Vector2[coords.Length + 2];
        for (int i = 0; i < coords.Length; i++) polyPts[i] = coords[i];
        polyPts[coords.Length] = new Vector2(coords[^1].X, padT + plotH);
        polyPts[coords.Length + 1] = new Vector2(coords[0].X, padT + plotH);

        canvas.AddChild(new Polygon2D
        {
            Polygon = polyPts,
            Color = new Color(TextSage.R, TextSage.G, TextSage.B, 0.13f),
            Antialiased = true,
        });

        // Segment-by-segment glowing Line2D (emerald climb, crimson steep cliff drop, amber bot throw)
        for (int i = 0; i < coords.Length - 1; i++)
        {
            FumbleSparkPoint next = pts[i + 1];
            float stepDelta = next.WinProb - pts[i].WinProb;
            bool isCliff = stepDelta <= -0.14f
                || string.Equals(next.Tag, "fumble", StringComparison.OrdinalIgnoreCase)
                || string.Equals(next.Tag, "bot_throw", StringComparison.OrdinalIgnoreCase);

            Color segColor = isCliff
                ? (string.Equals(next.Tag, "bot_throw", StringComparison.OrdinalIgnoreCase) && !isVictoryMode
                    ? TextGold
                    : TextCrimson)
                : (!isVictoryMode && next.WinProb < 0.36f && i >= coords.Length / 2
                    ? TextCrimsonDeep
                    : TextSage);

            Vector2[] seg = new[] { coords[i], coords[i + 1] };

            // Outer soft glow halo
            canvas.AddChild(new Line2D
            {
                Points = seg,
                Width = isCliff ? 10f : 7f,
                DefaultColor = new Color(segColor.R, segColor.G, segColor.B, 0.24f),
                Antialiased = true,
                JointMode = Line2D.LineJointMode.Round,
                BeginCapMode = Line2D.LineCapMode.Round,
                EndCapMode = Line2D.LineCapMode.Round,
            });

            // Crisp core stroke
            canvas.AddChild(new Line2D
            {
                Points = seg,
                Width = isCliff ? 4.2f : 3.2f,
                DefaultColor = segColor,
                Antialiased = true,
                JointMode = Line2D.LineJointMode.Round,
                BeginCapMode = Line2D.LineCapMode.Round,
                EndCapMode = Line2D.LineCapMode.Round,
            });
        }

        // Cliff / Clutch / Victory pins + callout chips
        int calloutsPlaced = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            FumbleSparkPoint p = pts[i];
            bool isTagged = !string.IsNullOrWhiteSpace(p.Tag) && !string.Equals(p.Tag, "defeat", StringComparison.OrdinalIgnoreCase);
            bool isHighlight = p.Floor == highlightFloor && highlightFloor > 0;
            if (!isTagged && !isHighlight) continue;

            Color pinColor = p.Tag.ToLowerInvariant() switch
            {
                "clutch" => TextSage,
                "victory" => TextGold,
                "bot_throw" => isVictoryMode ? TextCrimson : TextGold,
                _ => TextCrimson,
            };

            Vector2 c = coords[i];
            // Outer halo dot
            PanelContainer pinHalo = MakeFlatPanel(new Color(pinColor.R, pinColor.G, pinColor.B, 0.35f), Colors.Transparent, borderW: 0, radius: 10, padH: 0, padV: 0);
            pinHalo.Position = c - new Vector2(10, 10);
            pinHalo.Size = new Vector2(20, 20);
            canvas.AddChild(pinHalo);

            // Crisp core pin
            PanelContainer pinDot = MakeFlatPanel(CanvasInner, pinColor, borderW: 3, radius: 6, padH: 0, padV: 0);
            pinDot.Position = c - new Vector2(6, 6);
            pinDot.Size = new Vector2(12, 12);
            canvas.AddChild(pinDot);

            // Callout pill if labeled (cap at 4 so labels stay uncluttered)
            if (!string.IsNullOrWhiteSpace(p.CalloutLabel) && calloutsPlaced < 4)
            {
                calloutsPlaced++;
                Color bg = p.Tag.Equals("clutch", StringComparison.OrdinalIgnoreCase)
                    ? PanelSage
                    : (p.Tag.Equals("victory", StringComparison.OrdinalIgnoreCase)
                        ? PanelGoldOlive
                        : PanelCrimson);
                PanelContainer pill = MakePill(p.CalloutLabel, bg, pinColor, TextCream, 11, padH: 9, padV: 3);

                float approxW = Math.Clamp(p.CalloutLabel.Length * 7.2f + 22f, 64f, 200f);
                bool placeBelow = c.Y < padT + 44f || p.Tag.Equals("bot_throw", StringComparison.OrdinalIgnoreCase) && isVictoryMode;
                float px = Math.Clamp(c.X - approxW * 0.5f, padL + 4f, padL + plotW - approxW - 4f);
                float py = placeBelow
                    ? Math.Min(padT + plotH - 28f, c.Y + 14f)
                    : Math.Max(4f, c.Y - 34f);

                pill.Position = new Vector2(px, py);
                canvas.AddChild(pill);
            }
        }

        return canvas;
    }

    private static Control BuildCoopWpaSection(FumbleCardPayload payload)
    {
        VBoxContainer box = MakeVBox(8);

        HBoxContainer head = MakeHBox(8);
        box.AddChild(head);
        Label title = MakeLabel("WHO CARRIED? · WIN PROBABILITY ADDED (WPA)", 13, TextBrass, bold: true, outline: 1);
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        head.AddChild(title);
        head.AddChild(MakeLabel("Sum of Per-Turn Δpwin by Seat", 12, TextMuted, bold: false, outline: 1));

        var seats = payload.SeatWpas.Take(4).ToList();
        float maxAbs = Math.Max(0.20f, seats.Count > 0 ? seats.Max(s => MathF.Abs(s.WpaDelta)) : 0.40f);

        foreach (FumbleWpaBar seat in seats)
        {
            HBoxContainer row = MakeHBox(12);
            row.CustomMinimumSize = new Vector2(0, 38);
            box.AddChild(row);

            // Left name + subtitle
            VBoxContainer info = MakeVBox(1);
            info.CustomMinimumSize = new Vector2(214, 0);
            info.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            row.AddChild(info);
            Color nameColor = seat.WpaDelta < -0.05f ? TextCrimson : (seat.Seat == 0 ? TextGold : TextCream);
            info.AddChild(MakeLabel(FallbackText(seat.DisplayName, $"Seat {seat.Seat + 1}"), 14, nameColor, bold: true, outline: 1));
            string sub = !string.IsNullOrWhiteSpace(seat.RoleSubtitle)
                ? seat.RoleSubtitle
                : $"{FormatCharTitle(seat.CharacterId)} · {FumbleCardFileHelper.FormatPercent(seat.GmAgreement, 0)} GM";
            info.AddChild(MakeLabel(sub, 11, TextMuted, bold: false, outline: 0));

            // Center diverging bar track
            Control track = BuildDivergingWpaBar(seat.WpaDelta, maxAbs, width: 356f, height: 18f);
            track.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            row.AddChild(track);

            // Right signed percent
            Label pct = MakeLabel(
                FumbleCardFileHelper.FormatSignedPercent(seat.WpaDelta, 1),
                16,
                seat.WpaDelta >= 0f ? TextSage : TextCrimson,
                bold: true,
                outline: 1);
            pct.CustomMinimumSize = new Vector2(76, 0);
            pct.HorizontalAlignment = HorizontalAlignment.Right;
            pct.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            row.AddChild(pct);
        }

        return box;
    }

    private static Control BuildSoloTurnQualitySection(FumbleCardPayload payload)
    {
        VBoxContainer box = MakeVBox(10);

        HBoxContainer head = MakeHBox(8);
        box.AddChild(head);
        Label title = MakeLabel("SOLO TURN QUALITY BREAKDOWN", 13, TextBrass, bold: true, outline: 1);
        title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        head.AddChild(title);
        head.AddChild(MakeLabel($"GM Agreement: {FumbleCardFileHelper.FormatPercent(payload.HostGmAgreement, 1)}", 13, TextGold, bold: true, outline: 1));

        FumbleTurnQualityBreakdown q = payload.SoloTurnQuality;
        HBoxContainer tiles = MakeHBox(10);
        box.AddChild(tiles);
        tiles.AddChild(MakeKpiTile(q.ClutchCount.ToString(CultureInfo.InvariantCulture), "CLUTCH TURNS", TextSage));
        tiles.AddChild(MakeKpiTile(q.GmBestCount.ToString(CultureInfo.InvariantCulture), "GM BEST PLAYS", TextGold));
        tiles.AddChild(MakeKpiTile(q.InaccuracyCount.ToString(CultureInfo.InvariantCulture), "INACCURACIES", TextCream));
        tiles.AddChild(MakeKpiTile(q.FumbleCount.ToString(CultureInfo.InvariantCulture), "MAJOR FUMBLES", TextCrimson));

        PanelContainer mvpBar = MakeFlatPanel(PanelSlate, BorderSlate, borderW: 1, radius: 8, padH: 14, padV: 9);
        box.AddChild(mvpBar);
        HBoxContainer mvpRow = MakeHBox(12);
        mvpBar.AddChild(mvpRow);
        Label mvpLbl = MakeLabel($"★ DECK MVP: {FallbackText(q.MvpCardOrRelic, FormatCharTitle(payload.HostCharacterId))}", 14, TextCream, bold: true, outline: 1);
        mvpLbl.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        mvpRow.AddChild(mvpLbl);
        mvpRow.AddChild(MakeLabel(
            $"PEAK PWIN: {FumbleCardFileHelper.FormatPercent(payload.PeakWinProb, 1)}  ·  LOWEST HP: {Math.Max(1, q.LowestHpSurvived)}",
            13, TextSage, bold: true, outline: 1));

        return box;
    }

    private static Control BuildDivergingWpaBar(float delta, float maxAbs, float width, float height)
    {
        Control c = new Control
        {
            CustomMinimumSize = new Vector2(width, height),
            Size = new Vector2(width, height),
        };

        // Background trough
        PanelContainer bg = MakeFlatPanel(new Color(0.055f, 0.082f, 0.098f, 1f), BorderSlate, borderW: 1, radius: 5, padH: 0, padV: 0);
        bg.Position = Vector2.Zero;
        bg.Size = new Vector2(width, height);
        c.AddChild(bg);

        float midX = width * 0.5f;
        float magFrac = Math.Clamp(MathF.Abs(delta) / Math.Max(0.05f, maxAbs), 0.04f, 0.96f);
        float barW = magFrac * (midX - 4f);

        ColorRect fill = new ColorRect
        {
            Color = delta >= 0f ? TextSage : TextCrimson,
            Position = delta >= 0f ? new Vector2(midX, 2f) : new Vector2(midX - barW, 2f),
            Size = new Vector2(barW, height - 4f),
        };
        c.AddChild(fill);

        // Center zero-axis tick
        c.AddChild(new ColorRect
        {
            Color = new Color(0.95f, 0.92f, 0.84f, 0.55f),
            Position = new Vector2(midX - 1f, 0f),
            Size = new Vector2(2f, height),
        });

        return c;
    }

    private static Control BuildPwinDropBar(float before, float after, float width, float height)
    {
        Control c = new Control
        {
            CustomMinimumSize = new Vector2(width, height),
            Size = new Vector2(width, height),
        };

        PanelContainer trough = MakeFlatPanel(PanelDeep, BorderSlate, borderW: 1, radius: 6, padH: 0, padV: 0);
        trough.Position = Vector2.Zero;
        trough.Size = new Vector2(width, height);
        c.AddChild(trough);

        float b = Math.Clamp(before, 0f, 1f);
        float a = Math.Clamp(after, 0f, 1f);
        float minF = Math.Min(a, b);
        float maxF = Math.Max(a, b);

        // Remaining sage segment
        if (minF > 0.01f)
        {
            c.AddChild(new ColorRect
            {
                Color = TextSage,
                Position = new Vector2(2f, 2f),
                Size = new Vector2(Math.Max(4f, (width - 4f) * minF), height - 4f),
            });
        }

        // Lost crimson (or gained gold-sage) delta segment
        if (maxF - minF > 0.005f)
        {
            bool isDrop = a < b;
            float startX = 2f + (width - 4f) * minF;
            float segW = Math.Max(4f, (width - 4f) * (maxF - minF));
            c.AddChild(new ColorRect
            {
                Color = isDrop ? TextCrimsonDeep : TextGold,
                Position = new Vector2(startX, 2f),
                Size = new Vector2(segW, height - 4f),
            });
            // Marker divider line
            c.AddChild(new ColorRect
            {
                Color = TextCream,
                Position = new Vector2(startX, 0f),
                Size = new Vector2(2f, height),
            });
        }

        return c;
    }

    /// <summary>
    /// Renders an embedded combat/map screenshot (<see cref="TextureRect"/>) when available on
    /// <see cref="FumbleMomentCard.CapturedImageHandle"/>, or a crisp illustrated STS2 tactical
    /// board scene fallback so every preview and PNG looks complete even without a live capture.
    /// </summary>
    private static Control BuildBoardArtStage(
        FumbleMomentCard moment,
        float width,
        float height,
        bool showHandCompareStrip,
        bool showBotBadge,
        FumbleCardPayload payload,
        bool compactCaption = false)
    {
        Control stage = new Control
        {
            CustomMinimumSize = new Vector2(width, height),
            Size = new Vector2(width, height),
            ClipContents = true,
        };

        Texture2D? capturedTex = ResolveCapturedTexture(moment.CapturedImageHandle);
        if (capturedTex != null)
        {
            TextureRect imgRect = new TextureRect
            {
                Texture = capturedTex,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered,
                Position = Vector2.Zero,
                Size = new Vector2(width, height),
            };
            stage.AddChild(imgRect);

            // Subtle dark vignette at bottom for caption legibility
            stage.AddChild(new ColorRect
            {
                Color = new Color(0.03f, 0.05f, 0.07f, 0.52f),
                Position = new Vector2(0, height * 0.68f),
                Size = new Vector2(width, height * 0.32f),
            });
        }
        else
        {
            // Rich hand-crafted dark Spire combat stage fallback
            stage.AddChild(new ColorRect { Color = new Color(0.067f, 0.078f, 0.125f, 1f), Size = new Vector2(width, height) });
            stage.AddChild(new ColorRect
            {
                Color = new Color(0.098f, 0.094f, 0.145f, 0.90f),
                Position = new Vector2(0, height * 0.52f),
                Size = new Vector2(width, height * 0.48f),
            });

            // Subtle stone pillar silhouettes
            for (int p = 0; p < 5; p++)
            {
                stage.AddChild(new ColorRect
                {
                    Color = new Color(0.11f, 0.13f, 0.19f, 0.42f),
                    Position = new Vector2(width * (0.08f + p * 0.21f), 0f),
                    Size = new Vector2(width * 0.09f, height * 0.56f),
                });
            }

            // Left: Player emblem + HP bar
            PanelContainer heroBadge = MakeFlatPanel(PanelSlate, BorderBrass, borderW: 2, radius: 10, padH: 12, padV: 8);
            heroBadge.Position = new Vector2(width * 0.08f, height * 0.24f);
            heroBadge.CustomMinimumSize = new Vector2(150f, 64f);
            VBoxContainer hbCol = MakeVBox(4);
            heroBadge.AddChild(hbCol);
            hbCol.AddChild(MakeLabel(FormatCharUpper(payload.HostCharacterId), 13, TextGold, bold: true, outline: 1));
            hbCol.AddChild(MakeLabel($"HP {moment.Hp}/{Math.Max(1, moment.MaxHp)}", 16, TextCrimson, bold: true, outline: 2));
            stage.AddChild(heroBadge);

            // Right: Enemy encounter plaque + intent
            PanelContainer foeBadge = MakeFlatPanel(PanelCrimsonDeep, BorderCrimson, borderW: 2, radius: 10, padH: 12, padV: 8);
            foeBadge.Position = new Vector2(width - 186f, height * 0.24f);
            foeBadge.CustomMinimumSize = new Vector2(160f, 64f);
            VBoxContainer fbCol = MakeVBox(4);
            foeBadge.AddChild(fbCol);
            fbCol.AddChild(MakeLabel(FallbackText(moment.EncounterName, "Spire Foe"), 13, TextCream, bold: true, outline: 1));
            fbCol.AddChild(MakeLabel($"⚔ {Math.Max(0, moment.IncomingDamage)} INCOMING", 15, TextCrimson, bold: true, outline: 2));
            stage.AddChild(foeBadge);

            // Center encounter banner
            if (showBotBadge)
            {
                Label battleLbl = MakeLabel("COMBAT EVIDENCE", 28, TextGold * new Color(1, 1, 1, 0.85f), bold: true, outline: 3);
                battleLbl.Position = new Vector2(0, height * 0.36f);
                battleLbl.CustomMinimumSize = new Vector2(width, 40f);
                battleLbl.HorizontalAlignment = HorizontalAlignment.Center;
                stage.AddChild(battleLbl);
            }
        }

        // Top-right floor pill (for Concept B)
        if (showHandCompareStrip)
        {
            PanelContainer floorChip = MakePill(
                $"FLOOR {moment.Floor} · {FumbleCardFileHelper.FormatRomanAct(moment.Act).ToUpperInvariant()} · TURN {Math.Max(1, moment.Turn)}",
                new Color(0.06f, 0.09f, 0.12f, 0.90f), BorderSlate, TextCream, 12, padH: 12, padV: 5);
            floorChip.Position = new Vector2(width - 246f, 14f);
            stage.AddChild(floorChip);

            // Bottom hand comparison badges (IGNORED vs PLAYED)
            HBoxContainer handTags = MakeHBox(10);
            handTags.Position = new Vector2(18f, height - 62f);
            stage.AddChild(handTags);
            handTags.AddChild(MakePill(
                $"★ IGNORED: {Truncate(FallbackText(moment.GmPickSummary, "Defend"), 22)} ({FumbleCardFileHelper.FormatPercent(moment.GmConfidence, 0)} GM)",
                new Color(0.10f, 0.17f, 0.13f, 0.94f), BorderGoldBright, TextGold, 13, padH: 12, padV: 6));
            handTags.AddChild(MakePill(
                $"✕ PLAYED: {Truncate(FallbackText(moment.PlayedSummary, "Strike"), 20)}",
                new Color(0.32f, 0.11f, 0.11f, 0.94f), BorderCrimson, TextCream, 13, padH: 12, padV: 6));
        }

        // Bottom compact telemetry strip (for Concept D zoomed panel)
        if (compactCaption)
        {
            PanelContainer capBar = MakeFlatPanel(new Color(0.05f, 0.08f, 0.10f, 0.90f), Colors.Transparent, borderW: 0, radius: 0, padH: 12, padV: 6);
            capBar.Position = new Vector2(0, height - 32f);
            capBar.Size = new Vector2(width, 32f);
            HBoxContainer capRow = MakeHBox(8);
            capBar.AddChild(capRow);
            Label capLeft = MakeLabel($"HP {moment.Hp}/{Math.Max(1, moment.MaxHp)} · {moment.IncomingDamage} Incoming", 12, TextCream, bold: true, outline: 1);
            capLeft.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            capRow.AddChild(capLeft);
            capRow.AddChild(MakeLabel(
                $"{FumbleCardFileHelper.FormatPercent(moment.WinProbBefore, 1)} → {FumbleCardFileHelper.FormatPercent(moment.WinProbAfter, 1)} PWIN",
                12, TextGold, bold: true, outline: 1));
            stage.AddChild(capBar);
        }

        return stage;
    }

    private static Texture2D? ResolveCapturedTexture(object? handle)
    {
        if (handle == null) return null;
        try
        {
            if (handle is Texture2D tex && GodotObject.IsInstanceValid(tex))
            {
                return tex;
            }
            if (handle is Image img && GodotObject.IsInstanceValid(img) && !img.IsEmpty())
            {
                return ImageTexture.CreateFromImage(img);
            }
        }
        catch { /* fall back gracefully to illustrated stage */ }
        return null;
    }

    private static Control BuildChatBubbleRow(FumbleChatEntry entry)
    {
        HBoxContainer outer = MakeHBox(0);
        outer.Alignment = entry.IsBot ? BoxContainer.AlignmentMode.End : BoxContainer.AlignmentMode.Begin;

        VBoxContainer col = MakeVBox(4);
        outer.AddChild(col);

        string headerText = string.IsNullOrWhiteSpace(entry.Timestamp)
            ? entry.Speaker
            : $"{entry.Speaker} · {entry.Timestamp}";
        Label spLbl = MakeLabel(headerText, 12, entry.IsBot ? TextCrimson : TextSage, bold: true, outline: 1);
        spLbl.HorizontalAlignment = entry.IsBot ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        col.AddChild(spLbl);

        PanelContainer bubble = MakeFlatPanel(
            entry.IsBot ? PanelCrimson : new Color(0.118f, 0.212f, 0.239f, 1f),
            entry.IsBot ? BorderCrimson : BorderSage * new Color(1, 1, 1, 0.70f),
            borderW: 1,
            radius: 10,
            padH: 16,
            padV: 10);
        bubble.AddChild(MakeLabel($"\"{entry.Text}\"", 18, TextCream, bold: true, outline: 1));
        col.AddChild(bubble);

        return outer;
    }

    private static (Color PanelBg, Color PanelDeepBg, Color Border, Color Text) ResolveToneColors(FumbleDeltaTone tone) =>
        tone switch
        {
            FumbleDeltaTone.Positive => (PanelSage, PanelSage, BorderSage, TextSage),
            FumbleDeltaTone.Neutral => (PanelSlate, PanelSlate, BorderSlate, TextGold),
            _ => (PanelCrimson, PanelCrimsonDeep, BorderCrimson, TextCrimson),
        };

    private static Control BuildOffenderBotRow(FumbleWpaBar bot)
    {
        FumbleDeltaTone wpaTone = FumbleCardFileHelper.ClassifyDeltaTone(bot.WpaDelta);
        (Color badgeBg, Color rowBg, Color borderColor, Color textColor) = ResolveToneColors(wpaTone);
        PanelContainer rowPanel = MakeFlatPanel(rowBg, borderColor * new Color(1, 1, 1, 0.65f), borderW: 1, radius: 12, padH: 18, padV: 14);
        HBoxContainer row = MakeHBox(14);
        rowPanel.AddChild(row);

        row.AddChild(MakeEmblemBadge(
            FumbleCardFileHelper.FormatInitials(bot.DisplayName),
            badgeBg, borderColor, TextGold, sizePx: 48, fontSize: 18));

        VBoxContainer mid = MakeVBox(4, expandH: true);
        mid.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(mid);

        HBoxContainer top = MakeHBox(8);
        mid.AddChild(top);
        top.AddChild(MakeLabel(FallbackText(bot.DisplayName, "Bot"), 20, TextCream, bold: true, outline: 2));
        if (!string.IsNullOrWhiteSpace(bot.SoulTag))
        {
            top.AddChild(MakePill(bot.SoulTag, badgeBg, borderColor, textColor, 11, padH: 8, padV: 3));
        }

        if (!string.IsNullOrWhiteSpace(bot.WorstCrimeQuote))
        {
            mid.AddChild(MakeWrapLabel(bot.WorstCrimeQuote, 14, TextMuted, bold: false, outline: 1));
        }

        VBoxContainer right = MakeVBox(1);
        right.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(right);
        Label wpaLbl = MakeLabel(FumbleCardFileHelper.FormatSignedPercent(bot.WpaDelta, 1), 24, textColor, bold: true, outline: 2);
        wpaLbl.HorizontalAlignment = HorizontalAlignment.Right;
        right.AddChild(wpaLbl);
        Label wpaSub = MakeLabel("BOT WPA", 11, TextMuted, bold: true, outline: 0);
        wpaSub.HorizontalAlignment = HorizontalAlignment.Right;
        right.AddChild(wpaSub);

        return rowPanel;
    }

    private static Control BuildSoloClutchRow(string floorTag, string title, string detail, float deltaPwin)
    {
        PanelContainer rowPanel = MakeFlatPanel(PanelSage, BorderSage * new Color(1, 1, 1, 0.72f), borderW: 1, radius: 12, padH: 18, padV: 14);
        HBoxContainer row = MakeHBox(14);
        rowPanel.AddChild(row);

        row.AddChild(MakeEmblemBadge(floorTag, PanelGoldOlive, BorderGoldBright, TextGold, sizePx: 48, fontSize: 16));

        VBoxContainer mid = MakeVBox(4, expandH: true);
        mid.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(mid);
        mid.AddChild(MakeLabel(title, 19, TextCream, bold: true, outline: 2));
        mid.AddChild(MakeWrapLabel(Truncate(detail, 110), 14, TextMuted, bold: false, outline: 1));

        VBoxContainer right = MakeVBox(1);
        right.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        row.AddChild(right);
        Label valLbl = MakeLabel(FumbleCardFileHelper.FormatSignedPercent(deltaPwin, 1), 24, deltaPwin >= 0f ? TextSage : TextCrimson, bold: true, outline: 2);
        valLbl.HorizontalAlignment = HorizontalAlignment.Right;
        right.AddChild(valLbl);
        Label subLbl = MakeLabel("WIN PROB", 11, TextMuted, bold: true, outline: 0);
        subLbl.HorizontalAlignment = HorizontalAlignment.Right;
        right.AddChild(subLbl);

        return rowPanel;
    }

    // =========================================================================
    //  SHARED LAYOUT & STYLEBOX BUILDERS (100% Plain Godot 4 Controls)
    // =========================================================================
    private static (Control Root, VBoxContainer Body) CreateCardShell(
        int width,
        int height,
        Color outerBg,
        Color innerBg,
        Color frameBorder,
        int outerPad,
        int innerPad)
    {
        Control root = new Control
        {
            CustomMinimumSize = new Vector2(width, height),
            Size = new Vector2(width, height),
            ClipContents = true,
        };
        root.AddChild(new ColorRect { Color = outerBg, Size = new Vector2(width, height) });

        MarginContainer outerMargin = MakeMargin(outerPad, outerPad, outerPad, outerPad);
        outerMargin.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        root.AddChild(outerMargin);

        PanelContainer outerFrame = MakeFlatPanel(outerBg, frameBorder, borderW: 2, radius: 14, padH: 8, padV: 8);
        outerMargin.AddChild(outerFrame);

        PanelContainer innerFrame = MakeFlatPanel(innerBg, BorderBrassDim, borderW: 1, radius: 10, padH: innerPad, padV: innerPad);
        outerFrame.AddChild(innerFrame);

        VBoxContainer body = MakeVBox(14);
        body.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        body.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        innerFrame.AddChild(body);

        return (root, body);
    }

    private static PanelContainer MakeFlatPanel(
        Color bg,
        Color border,
        int borderW = 1,
        int radius = 10,
        int padH = 12,
        int padV = 10)
    {
        var panel = new PanelContainer();
        var sb = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border,
            BorderWidthLeft = borderW,
            BorderWidthTop = borderW,
            BorderWidthRight = borderW,
            BorderWidthBottom = borderW,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
        };
        panel.AddThemeStyleboxOverride("panel", sb);
        return panel;
    }

    private static PanelContainer MakePill(
        string text,
        Color bg,
        Color border,
        Color textColor,
        int fontSize,
        int padH = 12,
        int padV = 5)
    {
        PanelContainer pill = MakeFlatPanel(bg, border, borderW: 1, radius: 8, padH: padH, padV: padV);
        Label lbl = MakeLabel(text, fontSize, textColor, bold: true, outline: 1);
        lbl.HorizontalAlignment = HorizontalAlignment.Center;
        lbl.VerticalAlignment = VerticalAlignment.Center;
        pill.AddChild(lbl);
        return pill;
    }

    private static PanelContainer MakeEmblemBadge(
        string symbol,
        Color bg,
        Color border,
        Color fg,
        int sizePx,
        int fontSize)
    {
        PanelContainer badge = MakeFlatPanel(bg, border, borderW: 2, radius: sizePx / 4, padH: 0, padV: 0);
        badge.CustomMinimumSize = new Vector2(sizePx, sizePx);
        badge.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
        Label lbl = MakeLabel(symbol, fontSize, fg, bold: true, outline: 2);
        lbl.HorizontalAlignment = HorizontalAlignment.Center;
        lbl.VerticalAlignment = VerticalAlignment.Center;
        badge.AddChild(lbl);
        return badge;
    }

    private static PanelContainer MakeKpiTile(string value, string caption, Color valueColor)
    {
        PanelContainer tile = MakeFlatPanel(PanelDeep, BorderSlate, borderW: 1, radius: 10, padH: 10, padV: 12);
        tile.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        VBoxContainer col = MakeVBox(3);
        col.Alignment = BoxContainer.AlignmentMode.Center;
        tile.AddChild(col);
        Label v = MakeLabel(value, 24, valueColor, bold: true, outline: 2);
        v.HorizontalAlignment = HorizontalAlignment.Center;
        col.AddChild(v);
        Label c = MakeLabel(caption, 11, TextMuted, bold: true, outline: 0);
        c.HorizontalAlignment = HorizontalAlignment.Center;
        col.AddChild(c);
        return tile;
    }

    private static PanelContainer MakeCompactCompareBar(
        string tag,
        string value,
        Color bg,
        Color border,
        Color tagColor)
    {
        PanelContainer bar = MakeFlatPanel(bg, border, borderW: 1, radius: 10, padH: 14, padV: 10);
        HBoxContainer row = MakeHBox(10);
        bar.AddChild(row);
        Label t = MakeLabel(tag, 13, tagColor, bold: true, outline: 1);
        t.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        t.VerticalAlignment = VerticalAlignment.Center;
        row.AddChild(t);
        Label v = MakeLabel(Truncate(value, 28), 18, TextCream, bold: true, outline: 2);
        v.VerticalAlignment = VerticalAlignment.Center;
        row.AddChild(v);
        return bar;
    }

    private static HBoxContainer MakeFooterRow(string leftText, string rightText)
    {
        HBoxContainer row = MakeHBox(12);
        Label left = MakeLabel(leftText, 12, TextDim, bold: true, outline: 0);
        left.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        row.AddChild(left);
        row.AddChild(MakeLabel(rightText, 12, TextGold, bold: true, outline: 1));
        return row;
    }

    private static Label MakeLabel(string text, int fontSize, Color color, bool bold = false, int outline = 1)
    {
        var lbl = new Label { Text = text ?? "" };
        Sts2Theme.StyleLabel(lbl, fontSize: fontSize, color: color, bold: bold, outlineSize: outline);
        return lbl;
    }

    private static Label MakeWrapLabel(string text, int fontSize, Color color, bool bold = false, int outline = 1)
    {
        Label lbl = MakeLabel(text, fontSize, color, bold, outline);
        lbl.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        return lbl;
    }

    private static void AddAxisText(Control parent, string text, float x, float y, Color color, HorizontalAlignment align)
    {
        Label lbl = MakeLabel(text, 11, color, bold: true, outline: 0);
        lbl.Position = new Vector2(align == HorizontalAlignment.Center ? x - 34f : x, y);
        lbl.CustomMinimumSize = new Vector2(68f, 16f);
        lbl.HorizontalAlignment = align;
        parent.AddChild(lbl);
    }

    private static HBoxContainer MakeHBox(int sep)
    {
        var box = new HBoxContainer();
        box.AddThemeConstantOverride("separation", sep);
        return box;
    }

    private static VBoxContainer MakeVBox(int sep, bool expandH = false)
    {
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", sep);
        if (expandH) box.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        return box;
    }

    private static MarginContainer MakeMargin(int left, int top, int right, int bottom)
    {
        var m = new MarginContainer();
        m.AddThemeConstantOverride("margin_left", left);
        m.AddThemeConstantOverride("margin_top", top);
        m.AddThemeConstantOverride("margin_right", right);
        m.AddThemeConstantOverride("margin_bottom", bottom);
        return m;
    }

    private static ColorRect MakeHairline(Color c) => new ColorRect
    {
        Color = c,
        CustomMinimumSize = new Vector2(0, 1),
    };

    private static Control MakeFlexSpacer() => new Control { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
    private static Control MakeFlexSpacerH() => new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };

    private static string FallbackText(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    private static string FormatCharUpper(string? characterId) =>
        string.IsNullOrWhiteSpace(characterId) ? "IRONCLAD" : characterId.Trim().ToUpperInvariant();

    private static string FormatCharTitle(string? characterId)
    {
        if (string.IsNullOrWhiteSpace(characterId)) return "Ironclad";
        string t = characterId.Trim().ToLowerInvariant();
        return char.ToUpperInvariant(t[0]) + t.Substring(1);
    }

    private static string ShortSeed(string? seed)
    {
        string s = FallbackText(seed, "UNKNOWN");
        return s.Length <= 11 ? s : s.Substring(0, 11);
    }

    private static string Truncate(string? s, int maxLen)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= maxLen) return s ?? "";
        return s.Substring(0, Math.Max(1, maxLen - 1)).TrimEnd() + "…";
    }
}
