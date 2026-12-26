using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Models;

namespace TrainingGround;

internal sealed partial class MonsterShelf
{
    // One still per distinct model for this visit to the book. No files are
    // written and no scene instance is shared with a fight or the main preview.
    private readonly Dictionary<ModelId, Texture2D?> _thumbnails = new();
    private sealed record Thumbnail(MonsterModel Monster, TextureRect Picture, Label Caption);
    private readonly Dictionary<int, Thumbnail> _pendingThumbnails = new();
    private bool _renderingThumbnails;

    private async Task RefreshThumbnails()
    {
        if (_renderingThumbnails || _pendingThumbnails.Count == 0) return;
        _renderingThumbnails = true;
        try
        {
            // Recheck slots after each frame so reordering and removal are safe.
            while (_pendingThumbnails.Count > 0)
            {
                await Arena.NextFrame();
                if (!Live || _tray == null) return;
                MonsterModel? next = null;
                for (int i = 0; i < Draft.Count; i++)
                {
                    if (!_pendingThumbnails.TryGetValue(i, out var tile)) continue;
                    if (!_thumbnails.TryGetValue(tile.Monster.Id, out var texture))
                    {
                        next ??= tile.Monster;
                        continue;
                    }
                    _pendingThumbnails.Remove(i);
                    if (texture == null) continue;
                    tile.Picture.Texture = texture;
                    tile.Picture.Size = Vector2.One * (TileSide - 10);
                    tile.Caption.Hide();
                }
                if (next == null) break;
                _thumbnails[next.Id] = await RenderThumbnail(next);
            }
        }
        catch (Exception ex) { Plugin.Log.Warn("无法更新编队头像 " + ex.Message); }
        finally { _renderingThumbnails = false; }
    }

    private async Task<Texture2D?> RenderThumbnail(MonsterModel monster)
    {
        SubViewport? view = null;
        try
        {
            // Some multipart bosses live entirely in the room background.
            if (monster.Id.Entry is "CRUSHER" or "ROCKET") return null;
            const int size = 192;
            view = new SubViewport
            {
                Size = new Vector2I(size, size), TransparentBg = true, Disable3D = true,
                GuiDisableInput = true, RenderTargetUpdateMode = SubViewport.UpdateMode.Once
            };
            _host.AddChild(view);
            var model = monster.ToMutable();
            var visuals = model.CreateVisuals();
            view.AddChild(visuals);
            if (visuals.Bounds == null || visuals.SceneFilePath.EndsWith("/fallback.tscn", StringComparison.Ordinal))
                return null;
            if (visuals.SpineBody is { } spine)
            {
                model.GenerateAnimator(spine);
                visuals.SetUpSkin(model);
            }
            visuals.UpdatePhobiaMode(model);
            var bounds = visuals.Bounds.GetGlobalRect();
            float extent = Math.Max(bounds.Size.X, bounds.Size.Y);
            if (extent < 1 || !float.IsFinite(extent)) return null;
            float scale = size * .80f / extent;
            view.CanvasTransform = new Transform2D(Vector2.Right * scale, Vector2.Down * scale,
                Vector2.One * (size * .5f) - bounds.GetCenter() * scale);
            await view.ToSignal(RenderingServer.Singleton, RenderingServer.SignalName.FramePostDraw);
            if (!Live || !GodotObject.IsInstanceValid(view) || !view.IsInsideTree()) return null;
            using var image = view.GetTexture().GetImage();
            if (image == null || image.IsEmpty()) return null;
            var used = image.GetUsedRect();
            if (used.Size.X < 6 || used.Size.Y < 6) return null;
            using var portrait = image.GetRegion(used);
            return ImageTexture.CreateFromImage(portrait);
        }
        catch (Exception ex)
        {
            Plugin.Log.Warn($"无法生成编队头像 {monster.Id}，使用图鉴图标。{ex.Message}");
            return null;
        }
        finally { if (GodotObject.IsInstanceValid(view)) view!.QueueFree(); }
    }
}
