using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Godot;
using BotTheSpire.Telemetry;

namespace BotTheSpire.Ui;

/// <summary>
/// Unmistakably branded <b>BotTheSpire (Community Mod)</b> interactive bug-report modal.
/// Lets players optionally describe what happened, save a redacted local <c>.zip</c> backup first,
/// and (strictly on explicit button click) upload it over HTTPS using Godot's native
/// <see cref="HttpRequest"/> node (zero <c>System.Net.Http</c>, zero sockets, zero P/Invokes —
/// 100% Steam Workshop-safe across <c>v0.111.1</c>, <c>v0.114.0</c>, and <c>v0.115.0</c>).
///
/// Uses <see cref="Sts2ModalShell"/> in normal mode (Layer 124 — above <see cref="ModOptionsOverlay"/>,
/// Crash Recovery banner, and Safe Mode banner), and provides a pure-Godot fallback host when
/// <see cref="Entry.IsSafeMode"/> is true (zero <c>MegaCrit.*</c> / <c>Sts2Theme</c> dependencies).
/// </summary>
public sealed class BugReportModal
{
    public static BugReportModal? Instance { get; private set; }
    private static BugReportModal? _safeModeInstance;

    // Distinct BotTheSpire mod palette (teal-obsidian + antique gold) so players never confuse
    // this modal with an official Mega Crit / Slay the Spire 2 system dialog.
    private static readonly Color ModalNormalBg = new Color(0.067f, 0.129f, 0.157f, 0.98f);    // #112128 deep teal-obsidian
    private static readonly Color ModalSafeBg = new Color(0.141f, 0.067f, 0.067f, 0.98f);      // #241111 warm ember-obsidian
    private static readonly Color GoldAccent = new Color(0.937f, 0.784f, 0.318f, 1.0f);        // #EFC851 antique gold
    private static readonly Color SafeAccent = new Color(0.878f, 0.420f, 0.310f, 1.0f);        // #E06B4F amber-crimson
    private static readonly Color CreamText = new Color(1.000f, 0.965f, 0.886f, 1.0f);         // #FFF6E2
    private static readonly Color MutedCream = new Color(0.920f, 0.878f, 0.768f, 0.78f);
    private static readonly Color BrandPillBg = new Color(0.075f, 0.220f, 0.255f, 1.0f);       // #133841 oxidized teal
    private static readonly Color SafePillBg = new Color(0.260f, 0.095f, 0.088f, 1.0f);        // #421816 dark crimson
    private static readonly Color ChipBg = new Color(0.118f, 0.180f, 0.208f, 0.96f);
    private static readonly Color PrivacyBg = new Color(0.043f, 0.086f, 0.106f, 0.92f);
    private static readonly Color InputBg = new Color(0.039f, 0.075f, 0.094f, 0.98f);
    private static readonly Color BrassDimBorder = new Color(0.569f, 0.478f, 0.294f, 0.75f);
    private static readonly Color HairlineColor = new Color(0.910f, 0.863f, 0.745f, 0.22f);
    private static readonly Color StatusPendingBg = new Color(0.086f, 0.184f, 0.220f, 0.96f);
    private static readonly Color StatusPendingBorder = new Color(0.420f, 0.680f, 0.740f, 0.90f);
    private static readonly Color StatusOkBg = new Color(0.075f, 0.200f, 0.145f, 0.96f);
    private static readonly Color StatusOkBorder = new Color(0.424f, 0.720f, 0.540f, 0.95f);
    private static readonly Color StatusOkText = new Color(0.650f, 0.920f, 0.730f, 1.0f);
    private static readonly Color StatusWarnBg = new Color(0.235f, 0.145f, 0.070f, 0.96f);
    private static readonly Color StatusWarnBorder = new Color(0.900f, 0.630f, 0.280f, 0.95f);
    private static readonly Color StatusWarnText = new Color(0.980f, 0.820f, 0.460f, 1.0f);
    private static readonly Color StatusErrBg = new Color(0.260f, 0.090f, 0.086f, 0.96f);
    private static readonly Color StatusErrBorder = new Color(0.820f, 0.320f, 0.280f, 0.95f);
    private static readonly Color StatusErrText = new Color(0.980f, 0.600f, 0.560f, 1.0f);

    private readonly bool _isPureGodotSafeHost;
    private readonly Sts2ModalShell? _shell;
    private readonly Control _layer;
    private readonly ColorRect? _safeScrim;
    private readonly Button? _safeBackBtn;
    private readonly PanelContainer _modal;
    private readonly VBoxContainer _modalVbox;
    private readonly VBoxContainer _headerVbox;
    private readonly ScrollContainer _bodyScroll;
    private readonly VBoxContainer _bodyVbox;
    private readonly HBoxContainer _btnRow;

    private readonly PanelContainer _emblemBox;
    private readonly TextureRect? _emblemTex;
    private readonly Label _emblemGlyphLbl;
    private readonly PanelContainer _brandPill;
    private readonly Label _brandPillLbl;
    private readonly PanelContainer _kindChip;
    private readonly Label _kindChipLbl;
    private readonly Label _titleLbl;
    private readonly Label _subtitleLbl;
    private readonly Label _versionLbl;
    private readonly Label _inputLbl;
    private readonly TextEdit _noteEdit;
    private readonly Label _charCountLbl;
    private readonly Label _privacyLbl;

    private readonly PanelContainer _statusBox;
    private readonly Label _statusTitleLbl;
    private readonly Label _statusDetailLbl;
    private readonly HBoxContainer _statusActionsRow;
    private readonly Button _copyIdBtn;
    private readonly Button _copyPathBtn;
    private readonly Button _openFolderBtn;

    private readonly PanelContainer _historySection;
    private readonly Label _historyTitleLbl;
    private readonly VBoxContainer _historyListVbox;
    private readonly List<Label> _historyRowLabels = new List<Label>(BugReportHistoryHelper.DefaultVisibleEntries);
    private readonly List<Button> _historyCopyBtns = new List<Button>(BugReportHistoryHelper.DefaultVisibleEntries);

    private readonly Button _sendBtn;
    private readonly Button _saveLocalBtn;
    private readonly Button _cancelBtn;

    private HttpRequest? _httpRequest;
    private SceneTree? _safeSubscribedTree;
    private bool _safeEscWasDown;
    private bool _suppressTextChanged;
    private bool _isPreparing;
    private int _prepareGeneration;
    private bool _uploadInFlight;
    private int _uploadGeneration;
    private int _inFlightGeneration;
    private string _activeReportKind = BugReportUploadHelper.ReportKindManual;
    private string _lastSavedZipPath = "";
    private string _lastClipboardZipPath = "";
    private string _lastReportId = "";
    private string _lastContextSummary = "";
    private string _stagedPrimaryZipPath = "";
    private string _stagedDesktopCopyPath = "";
    private bool _explicitlySavedLocally;
    private bool _uploadSucceeded;
    private readonly HashSet<string> _preservedZipPaths = new HashSet<string>(StringComparer.Ordinal);
    private bool _dismissRecoveryOnSuccess;
    private byte[]? _preCapturedScreenshot;
    private Vector2 _lastViewportSize;
    private float _lastHeaderMinHeight;
    private float _lastBodyMinHeight;

    public bool IsVisible => GodotObject.IsInstanceValid(_modal) && _modal.Visible;
    public bool EscConsumedThisFrame { get; private set; }

    /// <summary>
    /// Opens the branded BotTheSpire Bug Report modal from anywhere (Mod Options, Crash Recovery banner,
    /// Safe Mode banner, or DevApi preview), automatically choosing the pure-Godot host in Safe Mode.
    /// </summary>
    public static void OpenGlobal(
        string reportKind = BugReportUploadHelper.ReportKindManual,
        string? contextSummary = null,
        bool dismissRecoveryOnSuccess = false)
    {
        try
        {
            if (Entry.IsSafeMode)
            {
                if (Engine.GetMainLoop() is not SceneTree tree || tree.Root == null)
                {
                    return;
                }
                if (_safeModeInstance == null || !GodotObject.IsInstanceValid(_safeModeInstance._modal))
                {
                    _safeModeInstance = new BugReportModal(tree.Root, pureGodotSafeHost: true);
                }
                _safeModeInstance.Open(reportKind, contextSummary, dismissRecoveryOnSuccess);
                return;
            }

            if (Instance == null || !GodotObject.IsInstanceValid(Instance._modal))
            {
                if (Engine.GetMainLoop() is SceneTree tree && tree.Root != null)
                {
                    Instance = new BugReportModal(tree.Root, pureGodotSafeHost: false);
                }
            }
            Instance?.Open(reportKind, contextSummary, dismissRecoveryOnSuccess);
        }
        catch (Exception ex)
        {
            try { Log.Warn($"[BugReportModal] OpenGlobal failed: {ex.Message}"); } catch { }
        }
    }

    public BugReportModal(Node root) : this(root, pureGodotSafeHost: false)
    {
    }

    private BugReportModal(Node root, bool pureGodotSafeHost)
    {
        _isPureGodotSafeHost = pureGodotSafeHost;
        if (!pureGodotSafeHost)
        {
            Instance = this;
            _shell = new Sts2ModalShell(root, new Sts2ModalShellOptions
            {
                LayerName = "BotTheSpireBugReportModal",
                Layer = Sts2ModalShellLayout.LayerBugReportModal,
                ScrimName = "BotTheSpireBugReportScrim",
                BackButtonName = "BotTheSpireBugReportBackButton",
                BackButtonTooltip = "Close Bug Report (Esc)",
                ScrimClickDismisses = true,
                OnDismiss = Close,
            });
            _layer = _shell.Layer;
            _modal = _shell.Modal;
        }
        else
        {
            _layer = OverlayHostStack.GetLayerHost(
                root,
                Sts2ModalShellLayout.LayerBugReportModal,
                "BotTheSpireBugReportModalSafeMode",
                OverlayScope.Global);

            _safeScrim = new ColorRect
            {
                Name = "BotTheSpireBugReportSafeScrim",
                Visible = false,
                Color = new Color(
                    Sts2ModalShellLayout.ScrimR,
                    Sts2ModalShellLayout.ScrimG,
                    Sts2ModalShellLayout.ScrimB,
                    Sts2ModalShellLayout.ScrimAlpha),
                Position = Vector2.Zero,
                Size = new Vector2(1920f, 1080f),
                MouseFilter = Control.MouseFilterEnum.Stop,
            };
            _safeScrim.GuiInput += ev =>
            {
                if (IsVisible && ev is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
                {
                    Close();
                }
            };
            _layer.AddChild(_safeScrim);

            _modal = new PanelContainer
            {
                Name = "BotTheSpireBugReportCard",
                Visible = false,
                MouseFilter = Control.MouseFilterEnum.Stop,
            };
            _layer.AddChild(_modal);

            _safeBackBtn = MakePureButton("← Back", primary: false, padH: 18, padV: 10, fontSize: 16);
            _safeBackBtn.Visible = false;
            _safeBackBtn.Pressed += Close;
            _layer.AddChild(_safeBackBtn);
        }

        _modal.AddThemeStyleboxOverride("panel", MakeModalPanelBox(isSafeVisual: pureGodotSafeHost));

        _modalVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _modalVbox.AddThemeConstantOverride("separation", 10);
        _modal.AddChild(_modalVbox);

        _headerVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _headerVbox.AddThemeConstantOverride("separation", 8);
        _modalVbox.AddChild(_headerVbox);

        // 1. Unmistakable Community Mod Brand Row
        var brandRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        brandRow.AddThemeConstantOverride("separation", 10);
        _headerVbox.AddChild(brandRow);

        _emblemBox = new PanelContainer
        {
            CustomMinimumSize = new Vector2(40f, 40f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _emblemBox.AddThemeStyleboxOverride("panel", MakeEmblemBox(isSafeVisual: pureGodotSafeHost));
        brandRow.AddChild(_emblemBox);

        if (!pureGodotSafeHost)
        {
            Texture2D? iconTex = null;
            try { iconTex = Sts2Theme.GetCharacterIcon("DEFECT"); } catch { iconTex = null; }
            if (iconTex != null && GodotObject.IsInstanceValid(iconTex))
            {
                _emblemTex = new TextureRect
                {
                    Texture = iconTex,
                    ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                    StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                    CustomMinimumSize = new Vector2(28f, 28f),
                    MouseFilter = Control.MouseFilterEnum.Ignore,
                };
                _emblemBox.AddChild(_emblemTex);
            }
        }

        _emblemGlyphLbl = new Label
        {
            Text = "🤖",
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visible = _emblemTex == null,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _emblemGlyphLbl.AddThemeFontSizeOverride("font_size", 20);
        _emblemBox.AddChild(_emblemGlyphLbl);

        var pillWrap = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        brandRow.AddChild(pillWrap);

        var pillHolder = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        pillWrap.AddChild(pillHolder);

        _brandPill = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _brandPill.AddThemeStyleboxOverride("panel", MakePillBox(isSafeVisual: pureGodotSafeHost));
        pillHolder.AddChild(_brandPill);

        _brandPillLbl = new Label
        {
            Text = pureGodotSafeHost ? BugReportUploadHelper.SafeModeBrandPillText : BugReportUploadHelper.BrandPillText,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_brandPillLbl, 11, GoldAccent, bold: true, outlineSize: 1);
        _brandPill.AddChild(_brandPillLbl);

        var chipWrap = new VBoxContainer
        {
            Alignment = BoxContainer.AlignmentMode.Center,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        brandRow.AddChild(chipWrap);

        _kindChip = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _kindChip.AddThemeStyleboxOverride("panel", MakeFlatBox(ChipBg, BrassDimBorder, 1, 6, 10, 4));
        chipWrap.AddChild(_kindChip);

        _kindChipLbl = new Label
        {
            Text = "Manual Report",
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_kindChipLbl, 11, MutedCream, bold: true, outlineSize: 0);
        _kindChip.AddChild(_kindChipLbl);

        // 2. Title + explicit "not Mega Crit" subtitle + version stamp
        _titleLbl = new Label
        {
            Text = BugReportUploadHelper.BugModalTitle,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_titleLbl, 21, GoldAccent, bold: true, outlineSize: 2);
        _headerVbox.AddChild(_titleLbl);

        _subtitleLbl = new Label
        {
            Text = BugReportUploadHelper.BugModalSubtitle,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_subtitleLbl, 13, CreamText, bold: false, outlineSize: 1);
        _headerVbox.AddChild(_subtitleLbl);

        _versionLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_versionLbl, 12, MutedCream, bold: false, outlineSize: 0);
        _headerVbox.AddChild(_versionLbl);

        _headerVbox.AddChild(new ColorRect
        {
            Color = HairlineColor,
            CustomMinimumSize = new Vector2(0f, 1f),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        });

        _bodyScroll = new ScrollContainer
        {
            Name = "BugReportBodyScroll",
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Pass,
        };
        _modalVbox.AddChild(_bodyScroll);

        _bodyVbox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _bodyVbox.AddThemeConstantOverride("separation", 10);
        _bodyScroll.AddChild(_bodyVbox);

        // 3. "What happened?" optional message input
        _inputLbl = new Label
        {
            Text = BugReportUploadHelper.BugModalInputLabel,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_inputLbl, 13, CreamText, bold: true, outlineSize: 1);
        _bodyVbox.AddChild(_inputLbl);

        _noteEdit = new TextEdit
        {
            Name = "BugReportNoteInput",
            CustomMinimumSize = new Vector2(0f, Sts2ModalShellLayout.BugReportNoteHeightDefault),
            WrapMode = TextEdit.LineWrappingMode.Boundary,
            PlaceholderText = BugReportUploadHelper.BugModalInputPlaceholder,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ScrollFitContentHeight = false,
        };
        _noteEdit.AddThemeStyleboxOverride("normal", MakeFlatBox(InputBg, BrassDimBorder, 1, 8, 12, 10));
        _noteEdit.AddThemeStyleboxOverride("focus", MakeFlatBox(InputBg, GoldAccent, 2, 8, 12, 10));
        _noteEdit.AddThemeColorOverride("font_color", CreamText);
        _noteEdit.AddThemeColorOverride("font_placeholder_color", new Color(0.82f, 0.78f, 0.68f, 0.50f));
        _noteEdit.AddThemeColorOverride("caret_color", GoldAccent);
        _noteEdit.AddThemeFontSizeOverride("font_size", 14);
        if (!pureGodotSafeHost)
        {
            Font? bodyFont = TryGetBodyFont();
            if (bodyFont != null) _noteEdit.AddThemeFontOverride("font", bodyFont);
        }
        _noteEdit.TextChanged += OnNoteTextChanged;
        _bodyVbox.AddChild(_noteEdit);

        _charCountLbl = new Label
        {
            Text = $"0 / {BugReportUploadHelper.MaxUserMessageChars}",
            HorizontalAlignment = HorizontalAlignment.Right,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_charCountLbl, 11, MutedCream, bold: false, outlineSize: 0);
        _bodyVbox.AddChild(_charCountLbl);

        // 4. Honest Privacy Box
        var privacyPanel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        privacyPanel.AddThemeStyleboxOverride("panel", MakeFlatBox(PrivacyBg, BrassDimBorder, 1, 8, (int)Sts2ModalShellLayout.BugReportInnerBoxPadH, 10));
        _bodyVbox.AddChild(privacyPanel);

        _privacyLbl = new Label
        {
            Text = "🔒 " + (pureGodotSafeHost ? BugReportUploadHelper.SafeModePrivacyNotice : BugReportUploadHelper.BugModalPrivacyNotice),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_privacyLbl, 12, MutedCream, bold: false, outlineSize: 0);
        privacyPanel.AddChild(_privacyLbl);

        // 5. Live Upload / Save Status Box (hidden until an action runs)
        _statusBox = new PanelContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _statusBox.AddThemeStyleboxOverride("panel", MakeFlatBox(StatusPendingBg, StatusPendingBorder, 1, 8, (int)Sts2ModalShellLayout.BugReportInnerBoxPadH, 10));
        _bodyVbox.AddChild(_statusBox);

        var statusVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        statusVbox.AddThemeConstantOverride("separation", 6);
        _statusBox.AddChild(statusVbox);

        _statusTitleLbl = new Label
        {
            Text = "",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_statusTitleLbl, 13, CreamText, bold: true, outlineSize: 1);
        statusVbox.AddChild(_statusTitleLbl);

        _statusDetailLbl = new Label
        {
            Text = "",
            Visible = false,
            AutowrapMode = TextServer.AutowrapMode.Arbitrary,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_statusDetailLbl, 12, MutedCream, bold: false, outlineSize: 0);
        statusVbox.AddChild(_statusDetailLbl);

        _statusActionsRow = new HBoxContainer
        {
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _statusActionsRow.AddThemeConstantOverride("separation", 8);
        statusVbox.AddChild(_statusActionsRow);

        _copyIdBtn = MakeActionButton("📋 Copy Report ID", primary: false, padH: 12, padV: 6, fontSize: 12);
        _copyIdBtn.Visible = false;
        _copyIdBtn.Pressed += OnCopyReportIdPressed;
        _statusActionsRow.AddChild(_copyIdBtn);

        _copyPathBtn = MakeActionButton("📋 Copy Zip Path", primary: false, padH: 12, padV: 6, fontSize: 12);
        _copyPathBtn.Visible = false;
        _copyPathBtn.Pressed += OnCopyZipPathPressed;
        _statusActionsRow.AddChild(_copyPathBtn);

#if WORKSHOP_BUILD
        _openFolderBtn = MakeActionButton("📋 Copy Folder Path", primary: false, padH: 12, padV: 6, fontSize: 12);
#else
        _openFolderBtn = MakeActionButton("📂 Open Folder", primary: false, padH: 12, padV: 6, fontSize: 12);
#endif
        _openFolderBtn.Visible = false;
        _openFolderBtn.Pressed += OnOpenFolderPressed;
        _statusActionsRow.AddChild(_openFolderBtn);

        // 5b. Recent Submitted Reports history (persisted locally in submitted_bug_reports.json)
        _historySection = new PanelContainer
        {
            Name = "BugReportHistorySection",
            Visible = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _historySection.AddThemeStyleboxOverride("panel", MakeFlatBox(PrivacyBg, HairlineColor, 1, 8, (int)Sts2ModalShellLayout.BugReportInnerBoxPadH, 8));
        _bodyVbox.AddChild(_historySection);

        var historyVbox = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        historyVbox.AddThemeConstantOverride("separation", 5);
        _historySection.AddChild(historyVbox);

        _historyTitleLbl = new Label
        {
            Text = "Recent Submitted Reports",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        ApplyLabelStyle(_historyTitleLbl, 12, GoldAccent, bold: true, outlineSize: 0);
        historyVbox.AddChild(_historyTitleLbl);

        _historyListVbox = new VBoxContainer
        {
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        _historyListVbox.AddThemeConstantOverride("separation", 4);
        historyVbox.AddChild(_historyListVbox);

        // 6. Primary Action Buttons: [📤 Send Report] [💾 Save Locally] [Cancel]
        _btnRow = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _btnRow.AddThemeConstantOverride("separation", 8);
        _modalVbox.AddChild(_btnRow);

        _sendBtn = MakeActionButton("📤 Send Report", primary: true, padH: 14, padV: 9, fontSize: 14);
        _sendBtn.Name = "BugReportSendButton";
        _sendBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _sendBtn.Pressed += OnSendReportPressed;
        _btnRow.AddChild(_sendBtn);

        _saveLocalBtn = MakeActionButton("💾 Save Locally", primary: false, padH: 12, padV: 9, fontSize: 13);
        _saveLocalBtn.Name = "BugReportSaveLocalButton";
        _saveLocalBtn.Pressed += OnSaveLocalOnlyPressed;
        _btnRow.AddChild(_saveLocalBtn);

        _cancelBtn = MakeActionButton("Cancel", primary: false, padH: 14, padV: 9, fontSize: 13);
        _cancelBtn.Name = "BugReportCancelButton";
        _cancelBtn.Pressed += OnCancelPressed;
        _btnRow.AddChild(_cancelBtn);
    }

    public void Open(
        string reportKind = BugReportUploadHelper.ReportKindManual,
        string? contextSummary = null,
        bool dismissRecoveryOnSuccess = false)
    {
        if (!GodotObject.IsInstanceValid(_modal)) return;

        // Clean up any leftover unpreserved staged files from a previous open before resetting state.
        CleanupUnpreservedStagedFiles();

        _activeReportKind = BugReportUploadHelper.NormalizeReportKind(reportKind);
        _lastContextSummary = contextSummary ?? "";
        _dismissRecoveryOnSuccess = dismissRecoveryOnSuccess;
        _lastSavedZipPath = "";
        _lastClipboardZipPath = "";
        _lastReportId = "";
        _stagedPrimaryZipPath = "";
        _stagedDesktopCopyPath = "";
        _explicitlySavedLocally = false;
        _uploadSucceeded = false;
        _preservedZipPaths.Clear();
        _uploadInFlight = false;
        _uploadGeneration++;
        int myPrepareGen = ++_prepareGeneration;
        _isPreparing = false;
        _preCapturedScreenshot = null;

        if (_httpRequest != null && GodotObject.IsInstanceValid(_httpRequest))
        {
            try { _httpRequest.CancelRequest(); } catch { }
        }

        bool isSafeVisual = _isPureGodotSafeHost
            || string.Equals(_activeReportKind, BugReportUploadHelper.ReportKindSafeMode, StringComparison.Ordinal);

        if (_isPureGodotSafeHost || Entry.IsSafeMode)
        {
            FinishOpen(isSafeVisual, preparing: false);
            return;
        }

        // Hide ModOptionsOverlay (F5) first so the raw screenshot capture is unobstructed (#114).
        if (Entry.OptionsOverlay?.IsVisible == true)
        {
            Entry.OptionsOverlay.Close();
            if (Engine.GetMainLoop() is SceneTree deferTree)
            {
                _ = OpenAfterOptionsHideAsync(deferTree, isSafeVisual, myPrepareGen);
                return;
            }
        }

        // Capture raw GPU texture fast (~10-20ms) WITHOUT resizing or PNG encoding, then show the
        // modal immediately with "Preparing bug report snapshot..." so the screen never appears frozen.
        Image? raw = null;
        try { raw = BugReportExporter.CaptureViewportRawImage(); } catch { raw = null; }

        if (Engine.GetMainLoop() is SceneTree tree)
        {
            FinishOpen(isSafeVisual, preparing: raw != null);
            if (raw != null)
            {
                _ = FinishPreparingAsync(tree, raw, myPrepareGen);
            }
            return;
        }

        try { _preCapturedScreenshot = BugReportExporter.EncodeImageToPng(raw); } catch { _preCapturedScreenshot = null; }
        FinishOpen(isSafeVisual, preparing: false);
    }

    private async Task OpenAfterOptionsHideAsync(SceneTree tree, bool isSafeVisual, int prepareGen)
    {
        try
        {
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        catch { }
        if (prepareGen != _prepareGeneration || !GodotObject.IsInstanceValid(_modal)) return;

        Image? raw = null;
        try { raw = BugReportExporter.CaptureViewportRawImage(); } catch { raw = null; }

        FinishOpen(isSafeVisual, preparing: raw != null);
        if (raw != null)
        {
            await FinishPreparingAsync(tree, raw, prepareGen);
        }
    }

    private async Task FinishPreparingAsync(SceneTree tree, Image raw, int prepareGen)
    {
        bool ownershipTransferred = false;
        try
        {
            // Yield frames so Godot visibly paints the "Preparing bug report snapshot..." modal
            // before any resize/PNG compression work begins.
            try
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
            catch { }

            if (prepareGen != _prepareGeneration || !GodotObject.IsInstanceValid(_modal) || !IsVisible)
            {
                return;
            }

            ownershipTransferred = true;
            byte[]? pngBytes = null;
            try
            {
                pngBytes = await Task.Run(() => BugReportExporter.EncodeImageToPng(raw));
            }
            catch (Exception ex)
            {
                try { Log.Warn($"[BugReportModal] Async screenshot encode failed: {ex.Message}"); } catch { }
                pngBytes = null;
            }

            if (prepareGen != _prepareGeneration || !GodotObject.IsInstanceValid(_modal) || !IsVisible)
            {
                return;
            }

            _preCapturedScreenshot = pngBytes;
            _isPreparing = false;
            ResetActionButtons();
            if (pngBytes != null && pngBytes.Length > 0)
            {
                ShowStatus(
                    StatusKind.Ok,
                    "✓ Snapshot ready — describe what happened and click Send.",
                    "",
                    showCopyId: false,
                    showCopyPath: false,
                    showOpenFolder: false);
            }
            else
            {
                ShowStatus(
                    StatusKind.Pending,
                    "✓ Ready — describe what happened and click Send.",
                    "(Screenshot unavailable — logs and flight-recorder timeline will still be included.)",
                    showCopyId: false,
                    showCopyPath: false,
                    showOpenFolder: false);
            }
        }
        finally
        {
            if (!ownershipTransferred)
            {
                try { raw.Dispose(); } catch { }
            }
        }
    }

    private void FinishOpen(bool isSafeVisual, bool preparing)
    {
        _isPreparing = preparing;
        _modal.AddThemeStyleboxOverride("panel", MakeModalPanelBox(isSafeVisual));
        _emblemBox.AddThemeStyleboxOverride("panel", MakeEmblemBox(isSafeVisual));
        _brandPill.AddThemeStyleboxOverride("panel", MakePillBox(isSafeVisual));
        _brandPillLbl.Text = isSafeVisual
            ? BugReportUploadHelper.SafeModeBrandPillText
            : BugReportUploadHelper.BrandPillText;
        _kindChipLbl.Text = BugReportUploadHelper.FormatReportKindLabel(_activeReportKind);
        _versionLbl.Text = BugReportUploadHelper.FormatBugModalVersionStamp(
            Entry.ModVersion,
            Entry.ModShortSha,
            BugReportExporter.Sts2VersionString,
            _activeReportKind);
        _privacyLbl.Text = "🔒 " + (isSafeVisual
            ? BugReportUploadHelper.SafeModePrivacyNotice
            : BugReportUploadHelper.BugModalPrivacyNotice);

        _suppressTextChanged = true;
        _noteEdit.Text = "";
        _suppressTextChanged = false;
        UpdateCharCount();
        RefreshRecentReportsUi(reposition: false);

        if (preparing)
        {
            _sendBtn.Disabled = true;
            _sendBtn.Text = "⏳ Preparing...";
            _saveLocalBtn.Disabled = true;
            _cancelBtn.Disabled = false;
            _statusBox.AddThemeStyleboxOverride("panel", MakeFlatBox(StatusPendingBg, StatusPendingBorder, 1, 8, 14, 10));
            _statusTitleLbl.Text = "⏳ Preparing bug report snapshot...";
            _statusTitleLbl.AddThemeColorOverride("font_color", CreamText);
            _statusDetailLbl.Text = "Compressing screenshot — nothing is saved or sent yet.";
            _statusDetailLbl.Visible = true;
            _copyIdBtn.Visible = false;
            _copyPathBtn.Visible = false;
            _openFolderBtn.Visible = false;
            _statusActionsRow.Visible = false;
            _statusBox.Visible = true;
        }
        else
        {
            _statusBox.Visible = false;
            _statusDetailLbl.Visible = false;
            _statusActionsRow.Visible = false;
            _copyIdBtn.Visible = false;
            _copyPathBtn.Visible = false;
            _openFolderBtn.Visible = false;
            ResetActionButtons();
        }

        Vector2 vp = GetViewportSize();
        if (_shell != null)
        {
            _shell.ResetEscapeEdge();
            _shell.Show(vp);
        }
        else
        {
            _safeEscWasDown = Input.IsKeyPressed(Key.Escape);
            if (_safeScrim != null && GodotObject.IsInstanceValid(_safeScrim))
            {
                _safeScrim.Position = Vector2.Zero;
                _safeScrim.Size = vp;
                _safeScrim.Visible = true;
            }
            if (_safeBackBtn != null && GodotObject.IsInstanceValid(_safeBackBtn))
            {
                _safeBackBtn.Visible = true;
            }
            _modal.Visible = true;
            SubscribeSafeModeFrameTick();
        }

        PositionCard(vp);
        Callable.From(() => PositionCard(GetViewportSize())).CallDeferred();
    }

    private void OnCancelPressed() => Close();

    public void Close()
    {
        _prepareGeneration++;
        _isPreparing = false;
        _uploadGeneration++;
        _uploadInFlight = false;
        _preCapturedScreenshot = null;
        if (_httpRequest != null && GodotObject.IsInstanceValid(_httpRequest))
        {
            try { _httpRequest.CancelRequest(); } catch { }
        }
        CleanupUnpreservedStagedFiles();
        UnsubscribeSafeModeFrameTick();
        if (_shell != null)
        {
            _shell.Hide();
        }
        else
        {
            if (GodotObject.IsInstanceValid(_modal)) _modal.Visible = false;
            if (_safeScrim != null && GodotObject.IsInstanceValid(_safeScrim)) _safeScrim.Visible = false;
            if (_safeBackBtn != null && GodotObject.IsInstanceValid(_safeBackBtn)) _safeBackBtn.Visible = false;
        }
    }

    private void CleanupUnpreservedStagedFiles()
    {
        string? primaryCandidate = !string.IsNullOrEmpty(_stagedPrimaryZipPath) && !_preservedZipPaths.Contains(_stagedPrimaryZipPath)
            ? _stagedPrimaryZipPath
            : null;
        string? desktopCandidate = !string.IsNullOrEmpty(_stagedDesktopCopyPath) && !_preservedZipPaths.Contains(_stagedDesktopCopyPath)
            ? _stagedDesktopCopyPath
            : null;

        if (primaryCandidate == null && desktopCandidate == null)
        {
            _stagedPrimaryZipPath = "";
            _stagedDesktopCopyPath = "";
            return;
        }

        BugReportCleanupResult cleaned = BugReportHistoryHelper.CleanupStagedFilesOnCancel(
            primaryCandidate,
            desktopCandidate,
            explicitlySavedLocally: _explicitlySavedLocally && primaryCandidate == null && desktopCandidate == null,
            uploadSucceeded: _uploadSucceeded && primaryCandidate == null && desktopCandidate == null);

        if (cleaned.DeletedCount > 0)
        {
            try { Log.Info($"[BugReportModal] Cancel cleaned up {cleaned.DeletedCount} staged bug-report file(s)."); } catch { }
        }
        _stagedPrimaryZipPath = "";
        _stagedDesktopCopyPath = "";
    }

    public void Shutdown()
    {
        Close();
        if (_httpRequest != null && GodotObject.IsInstanceValid(_httpRequest))
        {
            try { _httpRequest.QueueFree(); } catch { }
            _httpRequest = null;
        }
    }

    public void Tick()
    {
        EscConsumedThisFrame = false;
        if (!IsVisible) return;

        Vector2 vp = GetViewportSize();
        if (_shell != null)
        {
            _shell.TickAnimation(vp);
            if (_shell.PollEscapeEdge())
            {
                EscConsumedThisFrame = true;
                Close();
                return;
            }
        }
        else
        {
            bool escDown = Input.IsKeyPressed(Key.Escape);
            bool escEdge = escDown && !_safeEscWasDown;
            _safeEscWasDown = escDown;
            if (escEdge)
            {
                EscConsumedThisFrame = true;
                Sts2ModalShell.NotifyEscapeDismissed();
                Close();
                return;
            }
        }

        float curHeaderH = GodotObject.IsInstanceValid(_headerVbox) ? _headerVbox.GetCombinedMinimumSize().Y : _lastHeaderMinHeight;
        float curBodyH = GodotObject.IsInstanceValid(_bodyVbox) ? _bodyVbox.GetCombinedMinimumSize().Y : _lastBodyMinHeight;
        bool layoutDrifted = Math.Abs(curHeaderH - _lastHeaderMinHeight) > 1.5f
            || Math.Abs(curBodyH - _lastBodyMinHeight) > 1.5f
            || _modal.Size.Y > Sts2ModalShellLayout.BugReportMaxHeight + 0.5f;
        if (layoutDrifted || (vp.X > 100f && vp.Y > 100f && vp.DistanceSquaredTo(_lastViewportSize) > 2f))
        {
            PositionCard(vp);
        }
    }

    private void OnNoteTextChanged()
    {
        if (_suppressTextChanged) return;
        string text = _noteEdit.Text ?? "";
        if (text.Length > BugReportUploadHelper.MaxUserMessageChars)
        {
            int caretLine = _noteEdit.GetCaretLine();
            int caretCol = _noteEdit.GetCaretColumn();
            _suppressTextChanged = true;
            _noteEdit.Text = text.Substring(0, BugReportUploadHelper.MaxUserMessageChars);
            int maxLine = Math.Max(0, _noteEdit.GetLineCount() - 1);
            int safeLine = Math.Clamp(caretLine, 0, maxLine);
            int safeCol = Math.Clamp(caretCol, 0, _noteEdit.GetLine(safeLine).Length);
            _noteEdit.SetCaretLine(safeLine);
            _noteEdit.SetCaretColumn(safeCol);
            _suppressTextChanged = false;
        }
        UpdateCharCount();

        if (!_isPreparing && !_uploadInFlight && !string.IsNullOrEmpty(_lastReportId) && GodotObject.IsInstanceValid(_sendBtn))
        {
            _sendBtn.Disabled = false;
            _sendBtn.Text = "📤 Send Report";
        }
    }

    private void UpdateCharCount()
    {
        if (!GodotObject.IsInstanceValid(_charCountLbl)) return;
        int len = (_noteEdit.Text ?? "").Length;
        _charCountLbl.Text = $"{len} / {BugReportUploadHelper.MaxUserMessageChars}";
    }

    private void OnSaveLocalOnlyPressed()
    {
        if (_isPreparing || _uploadInFlight) return;
        string note = BuildFullUserNote();
        BugReportExportResult res = ExportLocalZip(note, copyToDesktop: true);
        if (res.Success)
        {
            _explicitlySavedLocally = true;
            if (!string.IsNullOrEmpty(res.PrimaryZipPath)) _preservedZipPaths.Add(res.PrimaryZipPath);
            if (!string.IsNullOrEmpty(res.DesktopCopyPath)) _preservedZipPaths.Add(res.DesktopCopyPath);
            CleanupUnpreservedStagedFiles();
            string readable = FormatReadableForDisplay(res.ClipboardPath);
            ShowStatus(
                StatusKind.Ok,
                "✅ Saved zip locally (no network upload sent)",
                readable,
                showCopyId: false,
                showCopyPath: true,
                showOpenFolder: true);
            if (_dismissRecoveryOnSuccess)
            {
                CrashSessionTracker.DismissRecoveryBanner();
            }
        }
        else
        {
            ShowStatus(
                StatusKind.Error,
                "⚠ Could not save bug report zip",
                BugReportUxFormatter.FormatErrorBody(res.ErrorMessage),
                showCopyId: false,
                showCopyPath: false,
                showOpenFolder: false);
        }
    }

    private void OnSendReportPressed()
    {
        if (_isPreparing || _uploadInFlight) return;

        // Clean up any previous unsent staged zip from an earlier failed attempt in this modal session.
        CleanupUnpreservedStagedFiles();

        string note = BuildFullUserNote();
        // Step 1: Save the redacted local backup inside <DataDir>/bug_reports/ ONLY (copyToDesktop: false)
        // so cloud uploads never litter the player's Desktop; Desktop copy happens only as upload-failure fallback.
        BugReportExportResult res = ExportLocalZip(note, copyToDesktop: false);
        if (!res.Success)
        {
            ShowStatus(
                StatusKind.Error,
                "⚠ Could not build bug report zip",
                BugReportUxFormatter.FormatErrorBody(res.ErrorMessage),
                showCopyId: false,
                showCopyPath: false,
                showOpenFolder: false);
            return;
        }
        _stagedPrimaryZipPath = res.PrimaryZipPath;
        _stagedDesktopCopyPath = "";
        _explicitlySavedLocally = false;
        _uploadSucceeded = false;

        string endpointUrl = BugReportUploadHelper.ResolveEndpointUrl(Entry.Config?.BugReportEndpointUrl);

        if (BugReportUploadHelper.IsPlaceholderEndpoint(endpointUrl))
        {
            string readablePath = EnsureDesktopFallbackCopy();
            ShowStatus(
                StatusKind.Warn,
                "⚠ Could not upload (cloud endpoint not configured yet) — saved locally instead!",
                readablePath,
                showCopyId: false,
                showCopyPath: true,
                showOpenFolder: true);
            if (_dismissRecoveryOnSuccess)
            {
                CrashSessionTracker.DismissRecoveryBanner();
            }
            return;
        }

        byte[] zipBytes;
        try
        {
            var fi = new FileInfo(res.PrimaryZipPath);
            if (fi.Length > BugReportUploadHelper.MaxUploadZipBytes)
            {
                string readablePath = EnsureDesktopFallbackCopy();
                ShowStatus(
                    StatusKind.Warn,
                    "⚠ Could not upload (report zip exceeds 10 MB limit) — saved locally instead!",
                    readablePath,
                    showCopyId: false,
                    showCopyPath: true,
                    showOpenFolder: true);
                if (_dismissRecoveryOnSuccess)
                {
                    CrashSessionTracker.DismissRecoveryBanner();
                }
                return;
            }
            zipBytes = File.ReadAllBytes(res.PrimaryZipPath);
        }
        catch (Exception ex)
        {
            string readablePath = EnsureDesktopFallbackCopy();
            ShowStatus(
                StatusKind.Warn,
                $"⚠ Could not upload ({BugReportUxFormatter.FormatErrorBody(ex.Message)}) — saved locally instead!",
                readablePath,
                showCopyId: false,
                showCopyPath: true,
                showOpenFolder: true);
            return;
        }

        // Step 2: Explicitly user-initiated HTTPS multipart POST via Workshop-safe Godot.HttpRequest.
        if (!EnsureHttpRequest())
        {
            string readablePath = EnsureDesktopFallbackCopy();
            ShowStatus(
                StatusKind.Warn,
                "⚠ Could not upload (HTTP client unavailable) — saved locally instead!",
                readablePath,
                showCopyId: false,
                showCopyPath: true,
                showOpenFolder: true);
            return;
        }

        string fileName = Path.GetFileName(res.PrimaryZipPath);
        string boundary = BugReportUploadHelper.GenerateMultipartBoundary();
        byte[] payload = BugReportUploadHelper.BuildMultipartBody(
            zipBytes,
            fileName,
            note,
            Entry.ModVersion,
            BugReportExporter.Sts2VersionString,
            _activeReportKind,
            boundary);

        string[] headers =
        {
            $"Content-Type: multipart/form-data; boundary={boundary}",
            "Accept: application/json",
            $"User-Agent: BotTheSpire/{Entry.ModVersion} (Godot; STS2 {BugReportExporter.Sts2VersionString})",
        };

        _uploadInFlight = true;
        _inFlightGeneration = ++_uploadGeneration;
        _sendBtn.Disabled = true;
        _sendBtn.Text = "⏳ Uploading...";
        _saveLocalBtn.Disabled = true;
        ShowStatus(
            StatusKind.Pending,
            "⏳ Uploading redacted report...",
            "Local backup already saved — waiting for BotTheSpire ingest server.",
            showCopyId: false,
            showCopyPath: false,
            showOpenFolder: false);

        Error err = _httpRequest!.RequestRaw(endpointUrl, headers, HttpClient.Method.Post, payload);
        if (err != Error.Ok)
        {
            _uploadInFlight = false;
            ResetActionButtons();
            string readablePath = EnsureDesktopFallbackCopy();
            ShowStatus(
                StatusKind.Warn,
                $"⚠ Could not upload (client error: {err}) — saved locally instead!",
                readablePath,
                showCopyId: false,
                showCopyPath: true,
                showOpenFolder: true);
        }
    }

    private void OnHttpRequestCompleted(long result, long responseCode, string[] headers, byte[] body)
    {
        if (!_uploadInFlight || _inFlightGeneration != _uploadGeneration)
        {
            return;
        }
        _uploadInFlight = false;
        if (!GodotObject.IsInstanceValid(_modal))
        {
            return;
        }

        string respText = "";
        try
        {
            if (body != null && body.Length > 0)
            {
                respText = Encoding.UTF8.GetString(body);
            }
        }
        catch { }

        if (result == (long)HttpRequest.Result.Success
            && BugReportUploadHelper.TryParseUploadResponse((int)responseCode, respText, out string reportId, out _))
        {
            string readablePath = FormatReadableForDisplay(_lastClipboardZipPath);
            _lastReportId = reportId;
            _uploadSucceeded = true;
            if (!string.IsNullOrEmpty(_lastSavedZipPath))
            {
                _preservedZipPaths.Add(_lastSavedZipPath);
            }
            _stagedPrimaryZipPath = "";
            _stagedDesktopCopyPath = "";

            string historySummary = !string.IsNullOrWhiteSpace(_noteEdit.Text)
                ? _noteEdit.Text
                : _lastContextSummary;
            try
            {
                string historyPath = BugReportHistoryHelper.ResolveHistoryPath(Entry.DataDir);
                BugReportHistoryHelper.AppendRecord(historyPath, new SubmittedBugReportRecord
                {
                    ReportId = reportId,
                    SubmittedUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    ModVersion = Entry.ModVersion,
                    Summary = BugReportHistoryHelper.SanitizeSummary(historySummary),
                    LocalZipPath = _lastSavedZipPath,
                });
            }
            catch (Exception ex)
            {
                try { Log.Warn($"[BugReportModal] History persist failed: {ex.Message}"); } catch { }
            }
            RefreshRecentReportsUi(reposition: false);

            _sendBtn.Disabled = true;
            _sendBtn.Text = "✓ Report Sent";
            _saveLocalBtn.Disabled = false;
            ShowStatus(
                StatusKind.Ok,
                $"✅ Sent to BotTheSpire! Report ID: {reportId}",
                $"(Local backup also saved at {readablePath})",
                showCopyId: true,
                showCopyPath: false,
                showOpenFolder: true);
            if (_dismissRecoveryOnSuccess)
            {
                CrashSessionTracker.DismissRecoveryBanner();
            }
        }
        else
        {
            string reason = BugReportUploadHelper.FormatGodotRequestResultError((int)result, (int)responseCode, respText);
            string readablePath = EnsureDesktopFallbackCopy();
            ResetActionButtons();
            ShowStatus(
                StatusKind.Warn,
                $"⚠ Could not upload ({reason}) — saved locally instead!",
                readablePath,
                showCopyId: false,
                showCopyPath: true,
                showOpenFolder: true);
            if (_dismissRecoveryOnSuccess)
            {
                CrashSessionTracker.DismissRecoveryBanner();
            }
        }
    }

    private BugReportExportResult ExportLocalZip(string note, bool copyToDesktop)
    {
        BugReportExportResult res = (_isPureGodotSafeHost || Entry.IsSafeMode)
            ? BugReportExporter.ExportSafeModeBugReportBundle(note, _activeReportKind, copyToDesktop: copyToDesktop)
            : BugReportExporter.ExportBugReportBundle(
                note,
                _activeReportKind,
                showToast: false,
                preCapturedScreenshot: _preCapturedScreenshot,
                copyToDesktop: copyToDesktop);

        if (res.Success)
        {
            _lastSavedZipPath = res.PrimaryZipPath;
            _lastClipboardZipPath = !string.IsNullOrEmpty(res.ClipboardPath) ? res.ClipboardPath : res.PrimaryZipPath;
        }
        return res;
    }

    private string EnsureDesktopFallbackCopy()
    {
        if (!string.IsNullOrWhiteSpace(_lastSavedZipPath))
        {
            string desktopDir = "";
            try { desktopDir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Desktop); } catch { }
            string desktopCopy = BugReportExporter.TryCopyZipToDirectory(_lastSavedZipPath, desktopDir);
            if (!string.IsNullOrEmpty(desktopCopy))
            {
                _lastClipboardZipPath = desktopCopy;
                if (!_preservedZipPaths.Contains(desktopCopy))
                {
                    _stagedDesktopCopyPath = desktopCopy;
                }
            }
            else if (string.IsNullOrEmpty(_lastClipboardZipPath))
            {
                _lastClipboardZipPath = _lastSavedZipPath;
            }
        }
        return FormatReadableForDisplay(_lastClipboardZipPath);
    }

    private string BuildFullUserNote()
    {
        string userText = (_noteEdit.Text ?? "").Trim();
        if (string.IsNullOrEmpty(userText) && !string.IsNullOrWhiteSpace(_lastContextSummary))
        {
            return BugReportUploadHelper.SanitizeUserMessage($"[Context] {_lastContextSummary}");
        }
        if (!string.IsNullOrEmpty(userText) && !string.IsNullOrWhiteSpace(_lastContextSummary))
        {
            return BugReportUploadHelper.SanitizeUserMessage($"{userText}\n\n[Context] {_lastContextSummary}");
        }
        return BugReportUploadHelper.SanitizeUserMessage(userText);
    }

    private bool EnsureHttpRequest()
    {
        if (_httpRequest != null && GodotObject.IsInstanceValid(_httpRequest))
        {
            return true;
        }
        try
        {
            if (!GodotObject.IsInstanceValid(_layer))
            {
                return false;
            }
            _httpRequest = new HttpRequest
            {
                Name = "BotTheSpireBugReportHttpRequest",
                UseThreads = true,
                Timeout = BugReportUploadHelper.UploadTimeoutSec,
                BodySizeLimit = 256 * 1024,
            };
            _httpRequest.RequestCompleted += OnHttpRequestCompleted;
            _layer.AddChild(_httpRequest);
            return true;
        }
        catch (Exception ex)
        {
            try { Log.Warn($"[BugReportModal] HttpRequest init failed: {ex.Message}"); } catch { }
            _httpRequest = null;
            return false;
        }
    }

    private void OnCopyReportIdPressed()
    {
        if (string.IsNullOrEmpty(_lastReportId)) return;
        try
        {
            DisplayServer.ClipboardSet(_lastReportId);
            _copyIdBtn.Text = "✅ Copied ID!";
        }
        catch { }
    }

    private void OnCopyZipPathPressed()
    {
        if (string.IsNullOrEmpty(_lastClipboardZipPath)) return;
        try
        {
            DisplayServer.ClipboardSet(_lastClipboardZipPath);
            _copyPathBtn.Text = "✅ Copied Path!";
        }
        catch { }
    }

    private void OnOpenFolderPressed()
    {
        try
        {
            string target = !string.IsNullOrEmpty(_lastSavedZipPath)
                ? _lastSavedZipPath
                : Entry.DataDir;
            bool ok = BugReportExporter.RevealBugReportFolder(target);
#if WORKSHOP_BUILD
            if (ok && GodotObject.IsInstanceValid(_openFolderBtn))
            {
                _openFolderBtn.Text = "✅ Copied Path!";
            }
#endif
        }
        catch { }
    }

    private enum StatusKind { Pending, Ok, Warn, Error }

    private void ShowStatus(
        StatusKind kind,
        string headline,
        string detail,
        bool showCopyId,
        bool showCopyPath,
        bool showOpenFolder)
    {
        (Color bg, Color border, Color titleColor) = kind switch
        {
            StatusKind.Ok => (StatusOkBg, StatusOkBorder, StatusOkText),
            StatusKind.Warn => (StatusWarnBg, StatusWarnBorder, StatusWarnText),
            StatusKind.Error => (StatusErrBg, StatusErrBorder, StatusErrText),
            _ => (StatusPendingBg, StatusPendingBorder, CreamText),
        };

        _statusBox.AddThemeStyleboxOverride("panel", MakeFlatBox(bg, border, 1, 8, 14, 10));
        _statusTitleLbl.Text = headline;
        _statusTitleLbl.AddThemeColorOverride("font_color", titleColor);
        _statusDetailLbl.Text = detail;
        _statusDetailLbl.Visible = !string.IsNullOrWhiteSpace(detail);

        _copyIdBtn.Text = "📋 Copy Report ID";
        _copyPathBtn.Text = "📋 Copy Zip Path";
        _copyIdBtn.Visible = showCopyId && !string.IsNullOrEmpty(_lastReportId);
        _copyPathBtn.Visible = showCopyPath && !string.IsNullOrEmpty(_lastClipboardZipPath);
        _openFolderBtn.Visible = showOpenFolder && !string.IsNullOrEmpty(_lastSavedZipPath);
        _statusActionsRow.Visible = _copyIdBtn.Visible || _copyPathBtn.Visible || _openFolderBtn.Visible;
        _statusBox.Visible = true;

        PositionCard(GetViewportSize());
        Callable.From(() => PositionCard(GetViewportSize())).CallDeferred();
    }

    private void ResetActionButtons()
    {
        _sendBtn.Disabled = _isPreparing;
        _sendBtn.Text = _isPreparing ? "⏳ Preparing..." : "📤 Send Report";
        _saveLocalBtn.Disabled = _isPreparing;
        _cancelBtn.Disabled = false;
    }

    private void RefreshRecentReportsUi(bool reposition = true)
    {
        if (!GodotObject.IsInstanceValid(_historySection) || !GodotObject.IsInstanceValid(_historyListVbox))
        {
            return;
        }

        _historyRowLabels.Clear();
        _historyCopyBtns.Clear();
        int existingCount = _historyListVbox.GetChildCount();
        for (int i = existingCount - 1; i >= 0; i--)
        {
            Node child = _historyListVbox.GetChild(i);
            _historyListVbox.RemoveChild(child);
            child.QueueFree();
        }

        List<SubmittedBugReportRecord> history;
        try
        {
            history = BugReportHistoryHelper.LoadHistory(BugReportHistoryHelper.ResolveHistoryPath(Entry.DataDir));
        }
        catch
        {
            history = new List<SubmittedBugReportRecord>();
        }

        if (history.Count == 0)
        {
            _historySection.Visible = false;
            if (reposition && IsVisible) PositionCard(GetViewportSize());
            return;
        }

        int showCount = Math.Min(history.Count, BugReportHistoryHelper.DefaultVisibleEntries);
        for (int i = 0; i < showCount; i++)
        {
            SubmittedBugReportRecord rec = history[i];
            string reportId = rec.ReportId;

            var row = new HBoxContainer
            {
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            row.AddThemeConstantOverride("separation", 8);

            var lbl = new Label
            {
                Text = BugReportHistoryHelper.FormatHistoryLine(rec),
                AutowrapMode = TextServer.AutowrapMode.WordSmart,
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                VerticalAlignment = VerticalAlignment.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            ApplyLabelStyle(lbl, 11, MutedCream, bold: false, outlineSize: 0);
            row.AddChild(lbl);
            _historyRowLabels.Add(lbl);

            var copyBtn = MakeActionButton("Copy ID", primary: false, padH: 10, padV: 4, fontSize: 11);
            copyBtn.SizeFlagsHorizontal = Control.SizeFlags.ShrinkEnd;
            copyBtn.SizeFlagsVertical = Control.SizeFlags.ShrinkCenter;
            copyBtn.Pressed += () =>
            {
                try
                {
                    DisplayServer.ClipboardSet(reportId);
                    for (int j = 0; j < _historyCopyBtns.Count; j++)
                    {
                        if (GodotObject.IsInstanceValid(_historyCopyBtns[j]))
                        {
                            _historyCopyBtns[j].Text = "Copy ID";
                        }
                    }
                    if (GodotObject.IsInstanceValid(copyBtn))
                    {
                        copyBtn.Text = "Copied!";
                    }
                }
                catch { }
            };
            row.AddChild(copyBtn);
            _historyCopyBtns.Add(copyBtn);

            _historyListVbox.AddChild(row);
        }

        _historySection.Visible = true;
        if (reposition && IsVisible)
        {
            PositionCard(GetViewportSize());
            Callable.From(() => PositionCard(GetViewportSize())).CallDeferred();
        }
    }

    private void PositionCard(Vector2 vp)
    {
        if (!GodotObject.IsInstanceValid(_modal) || !IsVisible) return;
        _lastViewportSize = vp;

        BugReportModalLayoutPlan widthPlan = Sts2ModalShellLayout.ComputeBugReportModalLayout(vp.X, vp.Y, 230f, 280f);
        float innerW = widthPlan.InnerWidth;
        float bodyW = widthPlan.BodyContentWidth;
        float innerBoxTextW = Math.Max(200f, bodyW - Sts2ModalShellLayout.BugReportInnerBoxPadH * 2f);
        float histLabelW = Math.Max(140f, innerBoxTextW - 92f);

        // Lock explicit horizontal widths BEFORE measuring minimum height so Godot's AutowrapMode
        // labels never report width-0 / single-word-column heights (4,000px+ explosion).
        _headerVbox.CustomMinimumSize = new Vector2(innerW, 0f);
        _titleLbl.CustomMinimumSize = new Vector2(innerW, 0f);
        _subtitleLbl.CustomMinimumSize = new Vector2(innerW, 0f);
        _versionLbl.CustomMinimumSize = new Vector2(innerW, 0f);

        _bodyVbox.CustomMinimumSize = new Vector2(bodyW, 0f);
        _inputLbl.CustomMinimumSize = new Vector2(bodyW, 0f);
        _noteEdit.CustomMinimumSize = new Vector2(bodyW, widthPlan.NoteHeight);
        _privacyLbl.CustomMinimumSize = new Vector2(innerBoxTextW, 0f);
        _statusTitleLbl.CustomMinimumSize = new Vector2(innerBoxTextW, 0f);
        _statusDetailLbl.CustomMinimumSize = new Vector2(innerBoxTextW, 0f);
        _historyTitleLbl.CustomMinimumSize = new Vector2(innerBoxTextW, 0f);
        for (int i = 0; i < _historyRowLabels.Count; i++)
        {
            if (GodotObject.IsInstanceValid(_historyRowLabels[i]))
            {
                _historyRowLabels[i].CustomMinimumSize = new Vector2(histLabelW, 0f);
            }
        }

        float headerH = _headerVbox.GetCombinedMinimumSize().Y;
        float footerH = _btnRow.GetCombinedMinimumSize().Y;
        float bodyNaturalH = _bodyVbox.GetCombinedMinimumSize().Y;
        _lastHeaderMinHeight = headerH;
        _lastBodyMinHeight = bodyNaturalH;

        float nonScrollH = (Sts2ModalShellLayout.BugReportPanelPadV * 2f) + headerH + footerH + 20f;
        BugReportModalLayoutPlan plan = Sts2ModalShellLayout.ComputeBugReportModalLayout(vp.X, vp.Y, nonScrollH, bodyNaturalH);

        _bodyScroll.CustomMinimumSize = new Vector2(plan.InnerWidth, plan.ScrollHeight);
        _bodyScroll.VerticalScrollMode = plan.NeedsScroll
            ? ScrollContainer.ScrollMode.Auto
            : ScrollContainer.ScrollMode.Disabled;

        _modal.CustomMinimumSize = new Vector2(plan.CardWidth, 0f);
        _modal.Size = new Vector2(plan.CardWidth, plan.CardHeight);
        _modal.ResetSize();
        Vector2 minSz = _modal.GetCombinedMinimumSize();
        float cardW = Math.Clamp(minSz.X, Math.Min(Sts2ModalShellLayout.BugReportMinWidth, plan.CardWidth), plan.CardWidth);
        float cardH = Math.Clamp(minSz.Y, 320f, plan.MaxModalHeight);
        _modal.Size = new Vector2(cardW, cardH);

        if (_shell != null)
        {
            _shell.PositionModal(vp, cardW, cardH, verticalBias: 0.46f);
        }
        else
        {
            if (_safeScrim != null && GodotObject.IsInstanceValid(_safeScrim))
            {
                _safeScrim.Position = Vector2.Zero;
                _safeScrim.Size = vp;
            }
            UiRectBounds r = Sts2ModalShellLayout.ComputeCenteredModalRect(vp.X, vp.Y, cardW, cardH, verticalBias: 0.46f);
            _modal.Position = new Vector2(r.X, r.Y);
            if (_safeBackBtn != null && GodotObject.IsInstanceValid(_safeBackBtn))
            {
                Sts2BackButtonLayout back = Sts2ModalShellLayout.ComputeBackButtonLayout(vp.X, vp.Y);
                _safeBackBtn.Position = new Vector2(16f, back.HitRect.Y + 20f);
            }
        }
    }

    private void SubscribeSafeModeFrameTick()
    {
        try
        {
            if (_safeSubscribedTree != null) return;
            if (Engine.GetMainLoop() is SceneTree tree)
            {
                _safeSubscribedTree = tree;
                tree.ProcessFrame += Tick;
            }
        }
        catch { }
    }

    private void UnsubscribeSafeModeFrameTick()
    {
        try
        {
            if (_safeSubscribedTree != null)
            {
                _safeSubscribedTree.ProcessFrame -= Tick;
                _safeSubscribedTree = null;
            }
        }
        catch { }
    }

    private Vector2 GetViewportSize() =>
        _layer.GetViewport()?.GetVisibleRect().Size
        ?? new Vector2(Sts2ModalShellLayout.RefViewportWidth, Sts2ModalShellLayout.RefViewportHeight);

    private static string FormatReadableForDisplay(string? fullPath)
    {
        string homeDir = "";
        string appDataDir = "";
        try { homeDir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile); } catch { }
        try { appDataDir = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData); } catch { }
        return BugReportUxFormatter.FormatReadablePath(fullPath, homeDir, appDataDir);
    }

    private void ApplyLabelStyle(Label lbl, int fontSize, Color color, bool bold, int outlineSize)
    {
        if (!_isPureGodotSafeHost)
        {
            try
            {
                Sts2Theme.StyleLabel(lbl, fontSize, color, bold: bold, outlineSize: outlineSize);
                return;
            }
            catch { }
        }
        lbl.AddThemeFontSizeOverride("font_size", fontSize);
        lbl.AddThemeColorOverride("font_color", color);
        if (outlineSize > 0)
        {
            lbl.AddThemeConstantOverride("outline_size", outlineSize);
            lbl.AddThemeColorOverride("font_outline_color", new Color(0.03f, 0.04f, 0.06f, 0.96f));
        }
    }

    private Button MakeActionButton(string text, bool primary, int padH, int padV, int fontSize)
    {
        if (!_isPureGodotSafeHost)
        {
            try
            {
                var btn = new Button
                {
                    Text = text,
                    FocusMode = Control.FocusModeEnum.None,
                    MouseFilter = Control.MouseFilterEnum.Stop,
                };
                Sts2Theme.StyleButton(btn, fontSize: fontSize, primary: primary, padH: padH, padV: padV);
                return btn;
            }
            catch { }
        }
        return MakePureButton(text, primary, padH, padV, fontSize);
    }

    private static Button MakePureButton(string text, bool primary, int padH, int padV, int fontSize)
    {
        var btn = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
        };
        Color fill = primary
            ? new Color(0.42f, 0.31f, 0.11f, 0.99f)
            : new Color(0.13f, 0.19f, 0.22f, 0.98f);
        Color hover = primary
            ? new Color(0.54f, 0.40f, 0.14f, 1.0f)
            : new Color(0.20f, 0.27f, 0.31f, 1.0f);
        Color border = primary ? GoldAccent : BrassDimBorder;

        btn.AddThemeFontSizeOverride("font_size", fontSize);
        btn.AddThemeColorOverride("font_color", CreamText);
        btn.AddThemeColorOverride("font_hover_color", Colors.White);
        btn.AddThemeColorOverride("font_disabled_color", new Color(0.85f, 0.82f, 0.75f, 0.55f));
        btn.AddThemeStyleboxOverride("normal", MakeFlatBox(fill, border, 1, 7, padH, padV));
        btn.AddThemeStyleboxOverride("hover", MakeFlatBox(hover, GoldAccent, 1, 7, padH, padV));
        btn.AddThemeStyleboxOverride("pressed", MakeFlatBox(fill.Darkened(0.16f), border, 1, 7, padH, padV));
        btn.AddThemeStyleboxOverride("disabled", MakeFlatBox(fill.Darkened(0.32f), BrassDimBorder, 1, 7, padH, padV));
        return btn;
    }

    private static Font? TryGetBodyFont()
    {
        try { return Sts2Theme.BodyFont; } catch { return null; }
    }

    private static StyleBoxFlat MakeModalPanelBox(bool isSafeVisual) => new StyleBoxFlat
    {
        BgColor = isSafeVisual ? ModalSafeBg : ModalNormalBg,
        BorderColor = isSafeVisual ? SafeAccent : GoldAccent,
        BorderWidthLeft = 5,
        BorderWidthTop = 2,
        BorderWidthRight = 2,
        BorderWidthBottom = 2,
        CornerRadiusTopLeft = 12,
        CornerRadiusTopRight = 12,
        CornerRadiusBottomLeft = 12,
        CornerRadiusBottomRight = 12,
        ContentMarginLeft = 26,
        ContentMarginRight = 26,
        ContentMarginTop = 22,
        ContentMarginBottom = 22,
        ShadowColor = new Color(0f, 0f, 0f, 0.68f),
        ShadowSize = 20,
        ShadowOffset = new Vector2(0f, 6f),
    };

    private static StyleBoxFlat MakeEmblemBox(bool isSafeVisual) => new StyleBoxFlat
    {
        BgColor = isSafeVisual ? SafePillBg : BrandPillBg,
        BorderColor = isSafeVisual ? SafeAccent : GoldAccent,
        BorderWidthLeft = 2,
        BorderWidthTop = 2,
        BorderWidthRight = 2,
        BorderWidthBottom = 2,
        CornerRadiusTopLeft = 10,
        CornerRadiusTopRight = 10,
        CornerRadiusBottomLeft = 10,
        CornerRadiusBottomRight = 10,
        ContentMarginLeft = 5,
        ContentMarginRight = 5,
        ContentMarginTop = 5,
        ContentMarginBottom = 5,
    };

    private static StyleBoxFlat MakePillBox(bool isSafeVisual) => new StyleBoxFlat
    {
        BgColor = isSafeVisual ? SafePillBg : BrandPillBg,
        BorderColor = GoldAccent,
        BorderWidthLeft = 1,
        BorderWidthTop = 1,
        BorderWidthRight = 1,
        BorderWidthBottom = 1,
        CornerRadiusTopLeft = 999,
        CornerRadiusTopRight = 999,
        CornerRadiusBottomLeft = 999,
        CornerRadiusBottomRight = 999,
        ContentMarginLeft = 12,
        ContentMarginRight = 12,
        ContentMarginTop = 4,
        ContentMarginBottom = 4,
    };

    private static StyleBoxFlat MakeFlatBox(Color bg, Color border, int bw, int radius, int padH, int padV) => new StyleBoxFlat
    {
        BgColor = bg,
        BorderColor = border,
        BorderWidthLeft = bw,
        BorderWidthTop = bw,
        BorderWidthRight = bw,
        BorderWidthBottom = bw,
        CornerRadiusTopLeft = radius,
        CornerRadiusTopRight = radius,
        CornerRadiusBottomLeft = radius,
        CornerRadiusBottomRight = radius,
        ContentMarginLeft = padH,
        ContentMarginRight = padH,
        ContentMarginTop = padV,
        ContentMarginBottom = padV,
    };

#if !WORKSHOP_BUILD
    internal Rect2? GetModalRectForDevApi()
    {
        if (!IsVisible || !GodotObject.IsInstanceValid(_modal)) return null;
        return new Rect2(_modal.GlobalPosition, _modal.Size);
    }

    internal bool OpenForDevApi(string? reportKind, string? contextSummary = null)
    {
        Open(
            string.IsNullOrWhiteSpace(reportKind) ? BugReportUploadHelper.ReportKindManual : reportKind!,
            contextSummary,
            dismissRecoveryOnSuccess: false);
        return IsVisible;
    }

    internal IEnumerable<(string Id, string Kind, Control? Ctrl, bool Visible, bool Enabled, string Text)> EnumerateControlsForDevApi()
    {
        bool vis = IsVisible;
        yield return ("bug_report.modal", "modal", _modal, vis, vis, _titleLbl.Text ?? "");
        Control? backCtrl = _shell != null ? _shell.DismissButton : _safeBackBtn;
        yield return ("bug_report.back", "button", backCtrl, vis && backCtrl != null && GodotObject.IsInstanceValid(backCtrl) && backCtrl.IsVisibleInTree(), true, "← Back");
        yield return ("bug_report.note", "input", _noteEdit, vis && GodotObject.IsInstanceValid(_noteEdit) && _noteEdit.IsVisibleInTree(), true, _noteEdit.Text ?? "");
        yield return ("bug_report.send", "button", _sendBtn, vis && GodotObject.IsInstanceValid(_sendBtn) && _sendBtn.IsVisibleInTree(), !_sendBtn.Disabled, _sendBtn.Text ?? "");
        yield return ("bug_report.save_local", "button", _saveLocalBtn, vis && GodotObject.IsInstanceValid(_saveLocalBtn) && _saveLocalBtn.IsVisibleInTree(), !_saveLocalBtn.Disabled, _saveLocalBtn.Text ?? "");
        yield return ("bug_report.cancel", "button", _cancelBtn, vis && GodotObject.IsInstanceValid(_cancelBtn) && _cancelBtn.IsVisibleInTree(), !_cancelBtn.Disabled, _cancelBtn.Text ?? "");
    }
#endif
}
