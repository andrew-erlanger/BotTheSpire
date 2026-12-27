using System;

namespace BotTheSpire.Ui;

/// <summary>
/// Pure-C# input &amp; visibility gating for <see cref="AiCommsOverlay"/> (zero Godot runtime dependencies).
/// Ensures Enter-to-Chat and C-to-Ping-Wheel work reliably even after the player clicks STS2 UI buttons
/// (where Godot leaves <c>Viewport.GuiGetFocusOwner()</c> pointing at a <c>Button</c>), while never
/// stealing keystrokes from active text fields (<c>LineEdit</c> / <c>TextEdit</c>).
/// </summary>
public static class AiCommsInputGate
{
    public const ulong ChatReopenCooldownMs = 160UL;
    public const ulong ImmediateEmptyEnterGuardMs = 100UL;
    public const ulong OpenFocusGraceMs = 100UL;

    /// <summary>
    /// Returns true when pressing Enter / KpEnter may open the Squad Comms free-text chat strip.
    /// Gated behind <paramref name="enableFreeChatBox"/> (OFF by default via <c>Config.EnableFreeChatBox</c>).
    /// When enabled, deliberately checks <paramref name="anyTextInputFocused"/> instead of requiring Godot's
    /// <c>GuiGetFocusOwner() == null</c>, so clicking any STS2 Button never breaks Enter-to-Chat.
    /// </summary>
    public static bool CanOpenChat(
        bool inCoopWithBots,
        bool modalOpen,
        bool wheelVisible,
        bool chatVisible,
        bool anyTextInputFocused,
        ulong nowMs,
        ulong chatClosedAtMs,
        bool enableFreeChatBox = false)
    {
        if (!enableFreeChatBox || !inCoopWithBots || modalOpen || wheelVisible || chatVisible || anyTextInputFocused)
        {
            return false;
        }
        if (chatClosedAtMs > 0UL && (nowMs < chatClosedAtMs || (nowMs - chatClosedAtMs) < ChatReopenCooldownMs))
        {
            return false;
        }
        return true;
    }

    /// <summary>
    /// Returns true when the <c>💬 Talk [Enter]</c> button inside the bottom-left Comms Dock
    /// should be visible. Hidden when <c>Config.EnableFreeChatBox</c> is <c>false</c> (default),
    /// while keeping <c>⚡ [C]</c> Quick-Ping Wheel and emerald <c>▶ Go! (Bots Waiting)</c> visible.
    /// </summary>
    public static bool ShouldShowTalkButton(bool enableFreeChatBox) => enableFreeChatBox;

    /// <summary>
    /// Returns true when pressing <c>F10</c> may stamp a <c>flag_cringe</c> marker into
    /// <c>BotTheSpire.banter.jsonl</c>. Active only in a live run, never in smoke tests,
    /// never while typing in any text input or chat strip, and never with modifier keys held.
    /// </summary>
    public static bool CanTriggerFlagCringeHotkey(
        bool inActiveRun,
        bool isSmokeTest,
        bool chatVisible,
        bool anyTextInputFocused,
        bool modifierHeld)
    {
        return inActiveRun && !isSmokeTest && !chatVisible && !anyTextInputFocused && !modifierHeld;
    }

    /// <summary>
    /// Returns true when pressing C may toggle the Spire Comms Emoji &amp; Quick-Ping Wheel.
    /// Unaffected by stale non-text Button focus; blocked while typing in any text field or while a modal/chat is open.
    /// </summary>
    public static bool CanToggleWheel(
        bool inCoopWithBots,
        bool modalOpen,
        bool chatVisible,
        bool anyTextInputFocused)
    {
        return inCoopWithBots && !modalOpen && !chatVisible && !anyTextInputFocused;
    }

    /// <summary>
    /// Returns true when the compact bottom-left Comms Dock (<c>💬 Talk [Enter]</c> + <c>⚡ [C]</c>)
    /// should be visible. Shown across ALL screen resolutions (Desktop &amp; Steam Deck) whenever a
    /// Co-op run with at least one AI bot is active and neither a modal nor the chat strip is open.
    /// </summary>
    public static bool ShouldShowCommsDock(
        bool inCoopWithBots,
        bool modalOpen,
        bool chatVisible)
    {
        return inCoopWithBots && !modalOpen && !chatVisible;
    }

    /// <summary>
    /// Classifies whether a Godot focused-control type name is a text-entry control that must block
    /// Enter / G hotkeys. Regular buttons (Button, BaseButton, NButton, TextureButton, etc.) return false.
    /// </summary>
    public static bool IsTextInputControlTypeName(string? controlTypeName)
    {
        if (string.IsNullOrWhiteSpace(controlTypeName)) return false;
        string trimmed = controlTypeName.Trim();
        return trimmed.Equals("LineEdit", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("TextEdit", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("CodeEdit", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Prevents a same-frame / immediate-bounce Enter key event from closing a freshly opened empty chat input.
    /// </summary>
    public static bool ShouldIgnoreImmediateEmptyEnter(string? inputText, ulong nowMs, ulong chatOpenedAtMs)
    {
        if (!string.IsNullOrWhiteSpace(inputText)) return false;
        if (chatOpenedAtMs == 0UL) return false;
        return nowMs < chatOpenedAtMs || (nowMs - chatOpenedAtMs) < ImmediateEmptyEnterGuardMs;
    }

    /// <summary>
    /// Returns true during the brief window right after clicking <c>💬 Talk [Enter]</c> so a spurious
    /// focus-exit from mouse-up doesn't immediately collapse the chat strip.
    /// </summary>
    public static bool IsWithinOpenFocusGrace(ulong nowMs, ulong chatOpenedAtMs)
    {
        if (chatOpenedAtMs == 0UL) return false;
        return nowMs < chatOpenedAtMs || (nowMs - chatOpenedAtMs) < OpenFocusGraceMs;
    }

    /// <summary>
    /// Pure-C# Comms Dock placement math shared by <see cref="AiCommsOverlay"/> and Tier 1 resolution
    /// matrix tests (<c>1920x1080</c>, <c>2560x1440</c>, <c>1280x800</c>). Anchors the dock above STS2's
    /// bottom-left Draw Pile &amp; Energy Orb while guaranteeing the dock stays strictly on-screen.
    /// </summary>
    public static (float X, float Y) ComputeCommsDockPosition(
        float viewportWidth,
        float viewportHeight,
        float dockWidth,
        float dockHeight,
        float safeTopY)
    {
        float vpW = (float.IsFinite(viewportWidth) && viewportWidth > 320f) ? viewportWidth : 1920f;
        float vpH = (float.IsFinite(viewportHeight) && viewportHeight > 240f) ? viewportHeight : 1080f;
        float w = (float.IsFinite(dockWidth) && dockWidth >= 48f) ? dockWidth : 204f;
        float h = (float.IsFinite(dockHeight) && dockHeight >= 24f) ? dockHeight : 40f;
        float topSafe = float.IsFinite(safeTopY) ? safeTopY : 110f;

        float x = Math.Clamp(22f, 0f, Math.Max(0f, vpW - w - 8f));
        float bottomClear = Math.Max(190f, vpH * 0.205f);
        float minY = Math.Max(110f, topSafe);
        float maxY = Math.Max(minY, vpH - h - 170f);
        float y = Math.Clamp(vpH - h - bottomClear, minY, maxY);
        return (x, y);
    }
}
