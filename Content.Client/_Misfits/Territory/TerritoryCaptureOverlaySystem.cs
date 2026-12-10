// #Cythisiax Added - turns on the banner capture circle and bar
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;

namespace Content.Client._Misfits.Territory;

public sealed class TerritoryCaptureOverlaySystem : EntitySystem
{
    [Dependency] private readonly IOverlayManager _overlays = default!;
    [Dependency] private readonly IEyeManager _eye = default!;
    [Dependency] private readonly IResourceCache _cache = default!;

    public override void Initialize()
    {
        base.Initialize();
        _overlays.AddOverlay(new TerritoryCaptureOverlay(EntityManager, _eye, _cache));
    }

    public override void Shutdown()
    {
        base.Shutdown();
        _overlays.RemoveOverlay<TerritoryCaptureOverlay>();
    }
}
