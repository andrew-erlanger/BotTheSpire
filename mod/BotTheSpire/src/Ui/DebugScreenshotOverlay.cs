#if !WORKSHOP_BUILD
using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using MegaCrit.Sts2.Core.Runs;
using BotTheSpire.FilmRoom;

namespace BotTheSpire.Ui;

/// <summary>
/// Dev-only (compiled ONLY when <c>WORKSHOP_BUILD</c> is NOT set) <c>F8</c> debug screenshot + freehand annotator.
///
/// <para><c>F8</c> freezes the current game frame and opens a full-screen annotation canvas on
/// <see cref="CanvasLayer"/> 125 (above every mod modal). Left-drag draws strokes, right-click / <c>Ctrl+Z</c> /
/// <c>Cmd+Z</c> undoes, <c>C</c> clears, <c>F8</c> / <c>Enter</c> saves, <c>Esc</c> cancels. Double-tapping
/// <c>F8</c> saves a clean, unannotated shot with zero clicks.</para>
///
/// <para>Saves under <c>&lt;DataDir&gt;/debug_shots/</c>: <c>shot_&lt;stamp&gt;.png</c> (annotated),
/// <c>shot_&lt;stamp&gt;_raw.png</c> (only when strokes were drawn), <c>shot_&lt;stamp&gt;.json</c> (game context), plus
/// <c>latest.png</c> / <c>latest.json</c>. Strokes are rasterized onto the full-resolution frame by
/// <see cref="DebugScreenshotAnnotator"/>, so the PNG matches what was drawn on screen exactly.</para>
///
/// <para>Built from stock Godot controls only (no <see cref="Control"/> subclassing). The canvas uses
/// <c>MouseFilter = Stop</c> so drags never click cards or buttons underneath.</para>
/// </summary>
public sealed class DebugScreenshotOverlay
{
    private const int LayerIndex = 125;

    private readonly Config _cfg;
    private readonly CanvasLayer _layer;
    private readonly Control _root;
    private readonly TextureRect _shot;
    private readonly Control _ink;
    private readonly PanelContainer _toolbar;
    private readonly Label _title;
    private readonly Label _count;
    private readonly Button[] _swatches = new Button[3];

    private readonly AnnotationStrokeStack _strokes = new AnnotationStrokeStack();
    private readonly List<Line2D> _lines = new List<Line2D>();
    private Line2D? _activeLine;

    private Image? _frozen;
    private ImageTexture? _texture;
    private DebugPenColor _pen = DebugPenColor.Red;
    private float _uiScale = 1f;
    private Vector2 _viewportSize;

    private bool _f8WasDown;
    private bool _enterWasDown;
    private bool _escWasDown;
    private bool _cWasDown;
    private bool _zWasDown;

    public bool IsOpen { get; private set; }

    public DebugScreenshotOverlay(Node root, Config cfg)
    {
        _cfg = cfg;
        _layer = new CanvasLayer { Name = "BotTheSpireDebugScreenshot", Layer = LayerIndex, Visible = false };
        root.AddChild(_layer);

        _root = new Control { Name = "DebugShotRoot", MouseFilter = Control.MouseFilterEnum.Stop };
        _root.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _layer.AddChild(_root);

        _shot = new TextureRect
        {
            Name = "DebugShotCanvas",
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.Scale,
            MouseFilter = Control.MouseFilterEnum.Stop,
            FocusMode = Control.FocusModeEnum.All,
            MouseDefaultCursorShape = Control.CursorShape.Cross,
        };
        _shot.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _shot.GuiInput += OnCanvasInput;
        _root.AddChild(_shot);

        _ink = new Control { Name = "DebugShotInk", MouseFilter = Control.MouseFilterEnum.Ignore };
        _ink.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _root.AddChild(_ink);

        // Thin red frame so it's obvious the game is frozen in annotate mode (UI only; never rasterized).
        Panel frame = new Panel { Name = "DebugShotFrame", MouseFilter = Control.MouseFilterEnum.Ignore };
        frame.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        frame.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            DrawCenter = false,
            BorderColor = new Color(1f, 0.090f, 0.267f, 0.85f),
            BorderWidthLeft = 3,
            BorderWidthTop = 3,
            BorderWidthRight = 3,
            BorderWidthBottom = 3,
        });
        _root.AddChild(frame);

        _toolbar = new PanelContainer { Name = "DebugShotToolbar", MouseFilter = Control.MouseFilterEnum.Stop };
        _toolbar.AddThemeStyleboxOverride("panel", Sts2Theme.MakeOctagonBox(
            new Color(0.031f, 0.043f, 0.059f, 0.94f),
            new Color(1f, 0.090f, 0.267f, 0.80f),
            padH: 12, padV: 6));
        _root.AddChild(_toolbar);

        HBoxContainer row = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 6);
        _toolbar.AddChild(row);

        _title = new Label { Text = "🖊 Draw Bug Annotation", VerticalAlignment = VerticalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddChild(_title);

        AddSwatch(row, DebugPenColor.Red, "🔴 Red");
        AddSwatch(row, DebugPenColor.Yellow, "🟡 Yellow");
        AddSwatch(row, DebugPenColor.Cyan, "🔵 Cyan");

        row.AddChild(MakeButton("↩ Undo", "Undo last stroke (Ctrl/Cmd+Z or Right-Click)", Undo));
        row.AddChild(MakeButton("🗑 Clear", "Clear all strokes (C)", ClearStrokes));
        row.AddChild(MakeButton("💾 Save (Enter/F8)", "Save annotated screenshot to debug_shots/ (Enter or F8)", Save, primary: true));
        row.AddChild(MakeButton("✕ Cancel (Esc)", "Discard and return to the game (Esc)", Cancel, danger: true));

        _count = new Label { Text = "", VerticalAlignment = VerticalAlignment.Center, MouseFilter = Control.MouseFilterEnum.Ignore };
        row.AddChild(_count);

        ApplyScale(1f);
        RefreshSwatches();
    }

    // =====================================================================
    //  Frame tick (hotkeys)
    // =====================================================================

    public void Tick()
    {
        bool f8 = Input.IsPhysicalKeyPressed(Key.F8);
        bool enter = Input.IsPhysicalKeyPressed(Key.Enter) || Input.IsPhysicalKeyPressed(Key.KpEnter);
        bool esc = Input.IsPhysicalKeyPressed(Key.Escape);
        bool c = Input.IsPhysicalKeyPressed(Key.C);
        bool z = Input.IsPhysicalKeyPressed(Key.Z);
        bool f8Edge = f8 && !_f8WasDown;
        bool enterEdge = enter && !_enterWasDown;
        bool escEdge = esc && !_escWasDown;
        bool cEdge = c && !_cWasDown;
        bool zEdge = z && !_zWasDown;
        _f8WasDown = f8;
        _enterWasDown = enter;
        _escWasDown = esc;
        _cWasDown = c;
        _zWasDown = z;

        bool ctrlOrCmd = Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Meta);
        bool anyModifier = ctrlOrCmd || Input.IsKeyPressed(Key.Alt) || Input.IsKeyPressed(Key.Shift);

        if (!IsOpen)
        {
            if (f8Edge && !anyModifier && !IsTextInputActive()) Open();
            return;
        }

        if (!GodotObject.IsInstanceValid(_layer) || !_layer.Visible)
        {
            ResetState();
            return;
        }

        if (escEdge) { Cancel(); return; }
        if (f8Edge || enterEdge) { Save(); return; }
        if (zEdge && ctrlOrCmd) { Undo(); return; }
        if (cEdge && !anyModifier) ClearStrokes();

        Vector2 vs = _root.GetViewportRect().Size;
        if ((vs - _viewportSize).LengthSquared() > 1f)
        {
            _viewportSize = vs;
            LayoutToolbar();
        }
    }

    private static bool IsTextInputActive()
    {
        if (Entry.Comms?.IsChatActive == true) return true;
        try
        {
            if (Engine.GetMainLoop() is SceneTree tree)
            {
                Control? focused = tree.Root?.GetViewport()?.GuiGetFocusOwner();
                if (AiCommsInputGate.IsTextInputControlTypeName(focused?.GetType().Name)) return true;
            }
        }
        catch { }
        return false;
    }

    // =====================================================================
    //  Open / close
    // =====================================================================

    public void Open()
    {
        if (IsOpen) return;
        Image? img = CaptureFrame(out Vector2 viewportSize);
        if (img == null)
        {
            Log.Warn("[DebugShot] F8 capture failed: empty viewport image.");
            FilmRoomTracker.Instance.ShowSubtleToast("📸 Debug shot failed — empty viewport", durationMs: 1_800UL);
            return;
        }

        _frozen = img;
        _texture = ImageTexture.CreateFromImage(img);
        _shot.Texture = _texture;
        _viewportSize = viewportSize;
        ClearLines();
        _strokes.Clear();

        float scale = 1f;
        try { scale = Sts2Theme.GetUiScale(viewportSize); } catch { }
        ApplyScale(scale);
        RefreshSwatches();
        RefreshCount();

        IsOpen = true;
        _layer.Visible = true;
        try { _shot.GrabFocus(); } catch { }
        Log.Info($"[DebugShot] F8 annotator opened ({img.GetWidth()}x{img.GetHeight()} frame, viewport {viewportSize.X:0}x{viewportSize.Y:0}).");
    }

    /// <summary>Grabs the last rendered frame (before this overlay becomes visible) as a frozen RGBA8 copy.</summary>
    private static Image? CaptureFrame(out Vector2 viewportSize)
    {
        viewportSize = Vector2.Zero;
        try
        {
            SceneTree? tree = Engine.GetMainLoop() as SceneTree;
            Viewport? vp = tree?.Root?.GetViewport();
            if (vp == null) return null;
            viewportSize = vp.GetVisibleRect().Size;
            Image? raw = vp.GetTexture()?.GetImage();
            if (raw == null || raw.GetWidth() <= 0 || raw.GetHeight() <= 0)
            {
                raw?.Dispose();
                return null;
            }
            if (raw.GetFormat() != Image.Format.Rgba8) raw.Convert(Image.Format.Rgba8);
            // GetImage() already returns a CPU-side copy; re-create from bytes so the frozen frame owns its buffer.
            Image frozen = Image.CreateFromData(raw.GetWidth(), raw.GetHeight(), false, Image.Format.Rgba8, raw.GetData());
            raw.Dispose();
            return frozen;
        }
        catch (Exception ex)
        {
            Log.Warn($"[DebugShot] CaptureFrame failed: {ex.Message}");
            return null;
        }
    }

    public void Cancel()
    {
        if (!IsOpen) return;
        int n = _strokes.Count;
        Close();
        Log.Info($"[DebugShot] Annotator cancelled (strokes discarded={n}).");
    }

    private void Close()
    {
        if (GodotObject.IsInstanceValid(_layer)) _layer.Visible = false;
        if (GodotObject.IsInstanceValid(_shot))
        {
            _shot.ReleaseFocus();
            _shot.Texture = null;
        }
        ResetState();
    }

    private void ResetState()
    {
        IsOpen = false;
        ClearLines();
        _strokes.Clear();
        _texture?.Dispose();
        _texture = null;
        _frozen?.Dispose();
        _frozen = null;
    }

    // =====================================================================
    //  Save
    // =====================================================================

    public void Save()
    {
        if (!IsOpen || _frozen == null) return;
        _strokes.EndStroke();
        Image frozen = _frozen;
        int strokeCount = _strokes.Count;
        try
        {
            int w = frozen.GetWidth();
            int h = frozen.GetHeight();
            byte[] rawPng = frozen.SavePngToBuffer();
            byte[] annotatedPng = rawPng;
            if (strokeCount > 0)
            {
                byte[] rgba = frozen.GetData();
                float canvasW = _shot.Size.X > 1f ? _shot.Size.X : _viewportSize.X;
                float radius = DebugScreenshotAnnotator.ImageRadiusPx(PenWidthCanvasPx, canvasW, w);
                DebugScreenshotAnnotator.RasterizeStrokes(rgba, w, h, _strokes.Strokes, radius);
                using Image annotated = Image.CreateFromData(w, h, false, Image.Format.Rgba8, rgba);
                annotatedPng = annotated.SavePngToBuffer();
            }

            string dir = Path.Combine(Entry.DataDir, DebugScreenshotAnnotator.ShotsDirName);
            DateTimeOffset now = DateTimeOffset.Now;
            DebugShotFileSet files = DebugScreenshotAnnotator.PlanFiles(dir, now.LocalDateTime);
            DebugShotContext ctx = BuildContext(now, files, strokeCount, w, h);
            string json = DebugScreenshotAnnotator.FormatContextJson(ctx);
            DebugScreenshotAnnotator.WriteShot(files, annotatedPng, strokeCount > 0 ? rawPng : null, json);

            Close();
            Log.Info($"[DebugShot] Saved {files.AnnotatedPath} (+ latest.png, strokes={strokeCount})");
            FilmRoomTracker.Instance.ShowSubtleToast(DebugScreenshotAnnotator.FormatSavedToast(strokeCount), durationMs: 2_200UL);
        }
        catch (Exception ex)
        {
            Log.Error($"[DebugShot] Save failed: {ex}");
            FilmRoomTracker.Instance.ShowSubtleToast($"📸 Debug shot save failed: {ex.Message}", durationMs: 3_000UL);
        }
    }

    private DebugShotContext BuildContext(DateTimeOffset now, DebugShotFileSet files, int strokeCount, int imgW, int imgH)
    {
        DebugShotContext ctx = new DebugShotContext
        {
            CapturedAt = now,
            File = Path.GetFileName(files.AnnotatedPath),
            RawFile = strokeCount > 0 ? Path.GetFileName(files.RawPath) : null,
            ModVersion = Entry.Version,
            Sts2Version =
#if STS2_V0115
                "v0.115",
#elif STS2_V0111
                "v0.111",
#else
                "v0.114",
#endif
            TutorOn = _cfg.TutorWhatIfMode,
            TutorMode = _cfg.TutorPlayMode.ToString(),
            ShinigamiMode = _cfg.ShinigamiMode,
            BrainMode = _cfg.BrainMode ?? "",
            StrokeCount = strokeCount,
            PointCount = _strokes.TotalPoints,
            ViewportWidth = (int)MathF.Round(_viewportSize.X),
            ViewportHeight = (int)MathF.Round(_viewportSize.Y),
            ImageWidth = imgW,
            ImageHeight = imgH,
        };
        try
        {
            RunManager? rm = RunManager.Instance;
            RunState? run = (rm != null && rm.IsInProgress) ? rm.State : null;
            if (run != null)
            {
                ctx.InRun = !run.IsGameOver;
                ctx.Floor = run.TotalFloor;
                ctx.Act = run.CurrentActIndex + 1;
                ctx.RoomType = run.CurrentRoom?.GetType().Name;
                ctx.PartySize = run.Players.Count;
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[DebugShot] Run context unavailable: {ex.Message}");
        }
        return ctx;
    }

    // =====================================================================
    //  Drawing
    // =====================================================================

    private float PenWidthCanvasPx => DebugScreenshotAnnotator.BasePenWidthPx * _uiScale;

    private void OnCanvasInput(InputEvent ev)
    {
        if (!IsOpen) return;
        if (ev is InputEventMouseButton mb)
        {
            if (mb.ButtonIndex == MouseButton.Left)
            {
                if (mb.Pressed) BeginStroke(mb.Position);
                else EndStroke();
            }
            else if (mb.ButtonIndex == MouseButton.Right && mb.Pressed)
            {
                Undo();
            }
            _shot.AcceptEvent();
        }
        else if (ev is InputEventMouseMotion mm)
        {
            if (_strokes.IsDrawing)
            {
                if ((mm.ButtonMask & MouseButtonMask.Left) != 0) ExtendStroke(mm.Position);
                else EndStroke();
            }
            _shot.AcceptEvent();
        }
        else if (ev is InputEventKey)
        {
            // Hotkeys are polled in Tick(); swallow keys so the game underneath doesn't also react.
            _shot.AcceptEvent();
        }
    }

    private (float X, float Y) ToNormalized(Vector2 local)
    {
        Vector2 size = _shot.Size;
        float w = size.X > 1f ? size.X : 1f;
        float h = size.Y > 1f ? size.Y : 1f;
        return (local.X / w, local.Y / h);
    }

    private Vector2 ToLocal((float X, float Y) p01) => new Vector2(p01.X * _shot.Size.X, p01.Y * _shot.Size.Y);

    private void BeginStroke(Vector2 local)
    {
        (float x, float y) = ToNormalized(local);
        AnnotationStroke stroke = _strokes.BeginStroke(_pen, x, y);
        if (stroke.Points.Count == 0)
        {
            // Point cap reached / non-finite input: drop the empty stroke so strokes and Line2Ds stay 1:1.
            _strokes.EndStroke();
            _activeLine = null;
            return;
        }
        ShotRgba c = stroke.Color;
        Line2D line = new Line2D
        {
            Width = PenWidthCanvasPx,
            DefaultColor = new Color(c.R / 255f, c.G / 255f, c.B / 255f, 1f),
            Antialiased = true,
            JointMode = Line2D.LineJointMode.Round,
            BeginCapMode = Line2D.LineCapMode.Round,
            EndCapMode = Line2D.LineCapMode.Round,
        };
        Vector2 p0 = ToLocal(stroke.Points[0]);
        line.AddPoint(p0);
        line.AddPoint(p0 + new Vector2(0.01f, 0f)); // single click renders as a round dot
        _ink.AddChild(line);
        _lines.Add(line);
        _activeLine = line;
        RefreshCount();
    }

    private void ExtendStroke(Vector2 local)
    {
        if (_activeLine == null || !GodotObject.IsInstanceValid(_activeLine)) return;
        (float x, float y) = ToNormalized(local);
        if (!_strokes.AddPoint(x, y)) return;
        IReadOnlyList<(float X, float Y)> pts = _strokes.Active!.Points;
        Vector2 p = ToLocal(pts[pts.Count - 1]);
        if (pts.Count == 2)
        {
            _activeLine.SetPointPosition(1, p); // replace the dot's placeholder point
        }
        else
        {
            _activeLine.AddPoint(p);
        }
    }

    private void EndStroke()
    {
        _strokes.EndStroke();
        _activeLine = null;
        RefreshCount();
    }

    public void Undo()
    {
        if (!IsOpen) return;
        _activeLine = null;
        if (!_strokes.Undo()) return;
        if (_lines.Count > 0)
        {
            Line2D last = _lines[_lines.Count - 1];
            _lines.RemoveAt(_lines.Count - 1);
            if (GodotObject.IsInstanceValid(last)) last.QueueFree();
        }
        RefreshCount();
    }

    public void ClearStrokes()
    {
        if (!IsOpen) return;
        _strokes.Clear();
        ClearLines();
        RefreshCount();
    }

    private void ClearLines()
    {
        foreach (Line2D l in _lines)
        {
            if (GodotObject.IsInstanceValid(l)) l.QueueFree();
        }
        _lines.Clear();
        _activeLine = null;
    }

    // =====================================================================
    //  Toolbar
    // =====================================================================

    private void AddSwatch(HBoxContainer row, DebugPenColor pen, string text)
    {
        Button b = new Button { Text = text, TooltipText = $"Pen color: {pen}", FocusMode = Control.FocusModeEnum.None };
        b.Pressed += () =>
        {
            _pen = pen;
            RefreshSwatches();
        };
        _swatches[(int)pen] = b;
        row.AddChild(b);
    }

    private static Button MakeButton(string text, string tooltip, Action onClick, bool primary = false, bool danger = false)
    {
        Button b = new Button { Text = text, TooltipText = tooltip, FocusMode = Control.FocusModeEnum.None };
        b.SetMeta("dbg_primary", primary);
        b.SetMeta("dbg_danger", danger);
        b.Pressed += onClick;
        return b;
    }

    private void ApplyScale(float s)
    {
        _uiScale = float.IsFinite(s) && s > 0f ? Math.Clamp(s, 0.6f, 2.5f) : 1f;
        int fontSize = (int)MathF.Round(13f * _uiScale);
        _title.AddThemeFontSizeOverride("font_size", fontSize);
        _title.AddThemeColorOverride("font_color", new Color(1f, 0.090f, 0.267f, 1f));
        if (Sts2Theme.BoldFont is Font bold) _title.AddThemeFontOverride("font", bold);
        _count.AddThemeFontSizeOverride("font_size", (int)MathF.Round(12f * _uiScale));
        _count.AddThemeColorOverride("font_color", Sts2Theme.MutedParchment);

        foreach (Node n in _title.GetParent().GetChildren())
        {
            if (n is not Button b || Array.IndexOf(_swatches, b) >= 0) continue;
            bool primary = b.HasMeta("dbg_primary") && b.GetMeta("dbg_primary").AsBool();
            bool danger = b.HasMeta("dbg_danger") && b.GetMeta("dbg_danger").AsBool();
            Sts2Theme.StyleButton(b, fontSize: fontSize, primary: primary, danger: danger, padH: 8, padV: 4);
        }
        LayoutToolbar();
    }

    private void RefreshSwatches()
    {
        int fontSize = (int)MathF.Round(13f * _uiScale);
        for (int i = 0; i < _swatches.Length; i++)
        {
            Button? b = _swatches[i];
            if (b == null) continue;
            DebugPenColor pen = (DebugPenColor)i;
            bool selected = pen == _pen;
            ShotRgba c = ShotRgba.FromPen(pen);
            Color penColor = new Color(c.R / 255f, c.G / 255f, c.B / 255f, 1f);
            Sts2Theme.StyleButton(b, fontSize: fontSize, primary: selected, textColor: penColor, padH: 8, padV: 4);
            b.AddThemeColorOverride("font_hover_color", penColor);
            b.AddThemeColorOverride("font_pressed_color", penColor);
            b.Text = (selected ? "▸ " : "") + SwatchLabel(pen);
        }
    }

    private static string SwatchLabel(DebugPenColor pen) => pen switch
    {
        DebugPenColor.Yellow => "🟡 Yellow",
        DebugPenColor.Cyan => "🔵 Cyan",
        _ => "🔴 Red",
    };

    private void RefreshCount()
    {
        int n = _strokes.Count;
        _count.Text = n == 0 ? "no strokes" : $"{n} stroke{(n == 1 ? "" : "s")}";
    }

    private void LayoutToolbar()
    {
        if (!GodotObject.IsInstanceValid(_toolbar)) return;
        _toolbar.ResetSize();
        Vector2 vs = _viewportSize.X > 1f ? _viewportSize : _root.GetViewportRect().Size;
        Vector2 size = _toolbar.GetCombinedMinimumSize();
        _toolbar.Position = new Vector2(MathF.Max(0f, (vs.X - size.X) * 0.5f), MathF.Round(10f * _uiScale));
    }
}
#endif
