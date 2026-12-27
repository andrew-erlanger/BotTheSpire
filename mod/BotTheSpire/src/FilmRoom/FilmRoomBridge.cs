using System;
using Godot;
using BotTheSpire.Ui;

namespace BotTheSpire.FilmRoom;

/// <summary>
/// Godot runtime layer of <see cref="FilmRoomBridge"/>. Decodes RAM-only moment PNG thumbnails
/// (<see cref="FilmRoomMoment.ScreenshotPngBytes"/>) cleanly via Godot's <see cref="Image.LoadPngFromBuffer"/>
/// and <see cref="ImageTexture.CreateFromImage"/> (100% Steam Workshop safe, zero P/Invokes).
/// </summary>
public static partial class FilmRoomBridge
{
    /// <summary>
    /// Converts a finalized live <see cref="FilmRoomRunSummary"/> into a <see cref="FumbleCardPayload"/>
    /// with decoded Godot <see cref="ImageTexture"/> thumbnails ready for <see cref="FumbleCardRenderer"/>.
    /// </summary>
    public static FumbleCardPayload ToCardPayload(FilmRoomRunSummary? summary)
    {
        return ToCardPayloadPure(summary, DecodePngBytesToTexture);
    }

    private static object? DecodePngBytesToTexture(byte[] pngBytes)
    {
        if (pngBytes == null || pngBytes.Length < 8) return null;
        try
        {
            using var img = new Image();
            Error err = img.LoadPngFromBuffer(pngBytes);
            if (err != Error.Ok || img.IsEmpty())
            {
                return null;
            }
            return ImageTexture.CreateFromImage(img);
        }
        catch (Exception ex)
        {
            Log.Warn($"[FilmRoom] Failed to decode moment PNG ({pngBytes.Length}B): {ex.Message}");
            return null;
        }
    }
}
