// #Cythisiax Added - plays the animated menu background one picture at a time.
// It used to load the whole clip at once, over a gig of graphics memory, and weaker PCs
// froze on the loading screen (issue #6). Now it only keeps the picture on screen and
// gets the next one ready in the background, throwing the old one out each time.
using System.IO;
using System.Threading.Tasks;
using Robust.Client.Graphics;
using Robust.Shared.ContentPack;
using Robust.Shared.Random;
using Robust.Shared.Timing;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Content.Client.Parallax;

/// <summary>
///     Plays the menu background clips. Every screen with the background shares this one,
///     so there's only ever one picture loaded.
/// </summary>
public sealed class MenuBackgroundFrames
{
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IResourceManager _res = default!;
    [Dependency] private readonly IClyde _clyde = default!;
    [Dependency] private readonly IRobustRandom _random = default!;
    [Dependency] private readonly ILogManager _logManager = default!;

    private const float FramesPerSecond = 10f;
    // How many times a clip plays before it swaps to the other one.
    private const int LoopsPerTheme = 2;

    private static readonly (string Dir, int Count)[] Themes =
    {
        ("/Textures/Parallaxes/brotherhood/", 156),
        ("/Textures/Parallaxes/vetranger/", 163),
    };

    // If a picture is missing the clip just loops early instead of breaking.
    private readonly int[] _counts = new int[Themes.Length];

    private bool _started;
    private int _theme;
    private double _cycleStart;

    private OwnedTexture? _current;
    private (int Theme, int Frame) _currentKey = (-1, -1);

    private Task<Image<Rgba32>?>? _pending;
    private (int Theme, int Frame) _pendingKey;

    private ISawmill _sawmill = default!;

    /// <summary>
    ///     The picture to show right now. Empty for a split second at the start, or if the clips are missing,
    ///     and the old space background shows instead.
    /// </summary>
    public Texture? GetFrame()
    {
        if (!_started)
            Start();

        CollectPending();

        if (!TryGetWanted(out var wanted))
            return _current;

        if (_pending == null && wanted != _currentKey)
            BeginDecode(wanted);

        return _current;
    }

    private void Start()
    {
        _started = true;
        _sawmill = _logManager.GetSawmill("menu.background");
        for (var i = 0; i < Themes.Length; i++)
            _counts[i] = Themes[i].Count;

        _theme = _random.Next(0, Themes.Length);
        _cycleStart = _timing.RealTime.TotalSeconds;
    }

    // Works out which clip and picture should be showing right now.
    private bool TryGetWanted(out (int Theme, int Frame) wanted)
    {
        wanted = default;

        // Skip a clip that won't load, give up if neither will.
        for (var tries = 0; _counts[_theme] == 0; tries++)
        {
            if (tries >= Themes.Length)
                return false;

            _theme = (_theme + 1) % Themes.Length;
            _cycleStart = _timing.RealTime.TotalSeconds;
        }

        var now = _timing.RealTime.TotalSeconds;
        var frameNumber = (int) ((now - _cycleStart) * FramesPerSecond);

        if (frameNumber >= _counts[_theme] * LoopsPerTheme)
        {
            _theme = (_theme + 1) % Themes.Length;
            _cycleStart = now;
            frameNumber = 0;

            if (_counts[_theme] == 0)
                return TryGetWanted(out wanted);
        }

        wanted = (_theme, frameNumber % _counts[_theme]);
        return true;
    }

    private void BeginDecode((int Theme, int Frame) key)
    {
        var path = $"{Themes[key.Theme].Dir}{key.Frame:D4}.jpg";
        var res = _res;
        _pendingKey = key;
        // Opening a picture is slow on weaker PCs, so it happens in the background and the game doesn't stall.
        _pending = Task.Run(() =>
        {
            if (!res.TryContentFileRead(path, out var stream))
                return null;

            using (stream)
            {
                return Image.Load<Rgba32>(stream);
            }
        });
    }

    // Once the next picture is ready, swap it in and throw the old one out.
    private void CollectPending()
    {
        if (_pending is not { IsCompleted: true } task)
            return;

        _pending = null;
        var key = _pendingKey;

        Image<Rgba32>? image = null;
        if (task.IsCompletedSuccessfully)
        {
            // Fine here, it's already done so nothing waits.
#pragma warning disable RA0004
            image = task.Result;
#pragma warning restore RA0004
        }
        else
            // #Cythisiax Fixed - the client sandbox blocks Exception.GetBaseException, which stopped the client loading. Just say which picture broke.
            _sawmill.Warning($"Couldn't load menu background picture {key.Frame} of clip {key.Theme}.");

        if (image == null)
        {
            // Missing or broken picture, end the clip right before it.
            _counts[key.Theme] = Math.Min(_counts[key.Theme], key.Frame);
            return;
        }

        using (image)
        {
            var texture = _clyde.LoadTextureFromImage(image, "menu-background");
            _current?.Dispose();
            _current = texture;
            _currentKey = key;
        }
    }
}
