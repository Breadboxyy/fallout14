// #Cythisiax Added - draws the capture circle around a banner and the capture bar with a head count above it
using System.Numerics;
using Content.Shared._Misfits.Territory;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Enums;

namespace Content.Client._Misfits.Territory;

public sealed class TerritoryCaptureOverlay : Overlay
{
    private const float CircleFill = 0.06f;
    private const float CircleLine = 0.85f;
    private const float ContestedFill = 0.3f;
    private const float BarWidth = 90f;
    private const float BarHeight = 9f;
    private const float BarLift = 46f;

    private static readonly Color PausedColor = new(0.55f, 0.55f, 0.55f);
    private static readonly Color ShortColor = new(0.9f, 0.25f, 0.25f);

    private readonly IEntityManager _entities;
    private readonly IEyeManager _eye;
    private readonly Font _font;

    public override OverlaySpace Space => OverlaySpace.WorldSpace | OverlaySpace.ScreenSpace;

    public TerritoryCaptureOverlay(IEntityManager entities, IEyeManager eye, IResourceCache cache)
    {
        _entities = entities;
        _eye = eye;
        _font = new VectorFont(cache.GetResource<FontResource>("/Fonts/NotoSans/NotoSans-Bold.ttf"), 10);
        ZIndex = 150;
    }

    protected override void Draw(in OverlayDrawArgs args)
    {
        var xforms = _entities.System<SharedTransformSystem>();
        var query = _entities.EntityQueryEnumerator<TerritoryCaptureComponent, TransformComponent>();

        while (query.MoveNext(out var uid, out var capture, out var xform))
        {
            if (xform.MapID != args.MapId)
                continue;

            var pos = xforms.GetWorldPosition(xform);

            if (args.Space == OverlaySpace.WorldSpace)
            {
                // the circle shows as long as any of it is on screen
                if (!args.WorldAABB.Enlarged(capture.Radius).Contains(pos))
                    continue;

                // faction colour while holding, the war map's contested grey while enemies fight over it
                var fought = capture.Status == TerritoryCaptureStatus.Paused;
                var color = fought ? TerritoryColors.Contested : capture.Color;
                args.WorldHandle.DrawCircle(pos, capture.Radius, color.WithAlpha(fought ? ContestedFill : CircleFill));
                args.WorldHandle.DrawCircle(pos, capture.Radius, color.WithAlpha(CircleLine), filled: false);
                continue;
            }

            if (!args.WorldAABB.Contains(pos))
                continue;

            DrawBar(args.ScreenHandle, _eye.WorldToScreen(pos), capture);
        }
    }

    private void DrawBar(DrawingHandleScreen handle, Vector2 screen, TerritoryCaptureComponent capture)
    {
        var topLeft = screen - new Vector2(BarWidth / 2f, BarLift);
        var back = UIBox2.FromDimensions(topLeft, new Vector2(BarWidth, BarHeight));

        var fillColor = capture.Status switch
        {
            TerritoryCaptureStatus.Paused => PausedColor,
            _ => capture.Color,
        };

        handle.DrawRect(new UIBox2(back.Left - 1.5f, back.Top - 1.5f, back.Right + 1.5f, back.Bottom + 1.5f), Color.Black.WithAlpha(0.8f));
        handle.DrawRect(back, new Color(0.12f, 0.12f, 0.12f, 0.9f));

        var progress = Math.Clamp(capture.Progress, 0f, 1f);
        if (progress > 0f)
            handle.DrawRect(new UIBox2(back.Left, back.Top, back.Left + back.Width * progress, back.Bottom), fillColor);

        var text = capture.Status == TerritoryCaptureStatus.Paused
            ? Loc.GetString("territory-capture-bar-paused", ("count", capture.Count), ("needed", capture.Needed), ("faction", capture.FactionName))
            : Loc.GetString("territory-capture-bar", ("count", capture.Count), ("needed", capture.Needed), ("faction", capture.FactionName));
        var textColor = capture.Status switch
        {
            TerritoryCaptureStatus.Short => ShortColor,
            TerritoryCaptureStatus.Paused => PausedColor,
            _ => Color.White,
        };

        var size = handle.GetDimensions(_font, text, 1f);
        var textPos = new Vector2(screen.X - size.X / 2f, back.Bottom + 3f);
        handle.DrawRect(UIBox2.FromDimensions(textPos - new Vector2(3f, 1f), size + new Vector2(6f, 2f)), Color.Black.WithAlpha(0.6f));
        handle.DrawString(_font, textPos, text, textColor);
    }
}
