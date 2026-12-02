using System.Collections.Generic;
using System.Numerics;
using Content.Client.Parallax.Managers;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Client.UserInterface;
using Robust.Shared.Random;
using Robust.Shared.Timing;
using Robust.Shared.ViewVariables;

namespace Content.Client.Parallax;

/// <summary>
///     Renders the parallax background as a UI control.
/// </summary>
public sealed class ParallaxControl : Control
{
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IParallaxManager _parallaxManager = default!;
    [Dependency] private readonly IRobustRandom _random = default!;
    [Dependency] private readonly IResourceCache _resCache = default!; // #Cythisiax Changed - needed to load the frame sequences

    [ViewVariables(VVAccess.ReadWrite)] public Vector2 Offset { get; set; }

    // #Cythisiax Changed - Fallout 14 animated loading/menu background (ported from fallout14-old).
    // Two JPG frame sequences, each plays through LoopsPerTheme times then it swaps to the other one.
    // If no frames can be loaded the original FastSpace parallax below is drawn instead.
    // #Cythisiax Changed - was 15, played the clips too fast
    private const float FramesPerSecond = 10f;
    // #Cythisiax Changed - swaps after whole loops now, the old 26 second timer cut clips off halfway
    private const int LoopsPerTheme = 2;
    private static readonly (string Dir, int Count)[] Themes =
    {
        ("/Textures/Parallaxes/brotherhood/", 156),
        ("/Textures/Parallaxes/vetranger/", 163),
    };

    private readonly List<Texture>?[] _themeFrames = new List<Texture>?[Themes.Length];
    private int _currentTheme;
    private float _cycleStartTime;

    public ParallaxControl()
    {
        IoCManager.InjectDependencies(this);

        Offset = new Vector2(_random.Next(0, 1000), _random.Next(0, 1000));
        RectClipContent = true;
        _parallaxManager.LoadParallaxByName("FastSpace");

        // #Cythisiax Changed - frames are loaded lazily per theme to avoid holding ~2.5 GB of 1080p textures at once
        _currentTheme = _random.Next(0, Themes.Length);
        _cycleStartTime = (float) _timing.RealTime.TotalSeconds;
    }

    // #Cythisiax Added - lazy frame loader, stops at the first missing frame
    private List<Texture> GetFrames(int theme)
    {
        if (_themeFrames[theme] is { } cached)
            return cached;

        var frames = new List<Texture>();
        var (dir, count) = Themes[theme];
        for (var i = 0; i < count; i++)
        {
            if (!_resCache.TryGetResource<TextureResource>($"{dir}{i:D4}.jpg", out var texRes))
                break;
            frames.Add(texRes.Texture);
        }

        _themeFrames[theme] = frames;
        return frames;
    }

    // #Cythisiax Added - draws the current video frame, scaled to cover the control
    private bool DrawFrames(DrawingHandleScreen handle)
    {
        var now = (float) _timing.RealTime.TotalSeconds;
        var elapsed = now - _cycleStartTime;
        var frames = GetFrames(_currentTheme);

        if (frames.Count > 0 && elapsed * FramesPerSecond >= frames.Count * LoopsPerTheme)
        {
            _currentTheme = (_currentTheme + 1) % Themes.Length;
            _cycleStartTime = now;
            elapsed = 0f;
            frames = GetFrames(_currentTheme);
        }

        if (frames.Count == 0)
        {
            // Try the other theme before giving up.
            frames = GetFrames((_currentTheme + 1) % Themes.Length);
            if (frames.Count == 0)
                return false;
        }

        var tex = frames[(int) (elapsed * FramesPerSecond) % frames.Count];
        var ourSize = PixelSize;
        var texSize = tex.Size;
        var scale = MathF.Max((float) ourSize.X / texSize.X, (float) ourSize.Y / texSize.Y);
        var drawSize = new Vector2(texSize.X * scale, texSize.Y * scale);
        // #Cythisiax Fixed - removed the sideways drift, it slid the picture 10px and snapped back every second
        var origin = (ourSize - drawSize) / 2f;

        handle.DrawTextureRect(tex, UIBox2.FromDimensions(origin, drawSize));
        return true;
    }

    protected override void Draw(DrawingHandleScreen handle)
    {
        // #Cythisiax Changed - prefer the Fallout 14 frame sequence, fall back to the stock parallax
        if (DrawFrames(handle))
            return;

        foreach (var layer in _parallaxManager.GetParallaxLayers("FastSpace"))
        {
            var tex = layer.Texture;
            var texSize = (tex.Size.X * (int) Size.X, tex.Size.Y * (int) Size.X) * layer.Config.Scale.Floored() / 1920;
            var ourSize = PixelSize;

            var currentTime = (float) _timing.RealTime.TotalSeconds;
            var offset = Offset + new Vector2(currentTime * 100f, currentTime * 0f);

            if (layer.Config.Tiled)
            {
                // Multiply offset by slowness to match normal parallax
                var scaledOffset = (offset * layer.Config.Slowness).Floored();

                // Then modulo the scaled offset by the size to prevent drawing a bunch of offscreen tiles for really small images.
                scaledOffset.X %= texSize.X;
                scaledOffset.Y %= texSize.Y;

                // Note: scaledOffset must never be below 0 or there will be visual issues.
                // It could be allowed to be >= texSize on a given axis but that would be wasteful.

                for (var x = -scaledOffset.X; x < ourSize.X; x += texSize.X)
                {
                    for (var y = -scaledOffset.Y; y < ourSize.Y; y += texSize.Y)
                    {
                        handle.DrawTextureRect(tex, UIBox2.FromDimensions(new Vector2(x, y), texSize));
                    }
                }
            }
            else
            {
                var origin = ((ourSize - texSize) / 2) + layer.Config.ControlHomePosition;
                handle.DrawTextureRect(tex, UIBox2.FromDimensions(origin, texSize));
            }
        }
    }
}

