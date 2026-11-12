using Tiger.Schema.Activity;

namespace Charm.Renderer;

public partial class CharmRenderer
{
    private CinematicPlayer? _cinematicPlayer;
    public CinematicPlayer? CurrentCinematic => _cinematicPlayer;

    public void LoadCinematic(Cinematic cinematic)
    {
        StopCinematic();

        World?.Dispose();
        GroupVisibility.Clear();
        Viewport.ShowSkele = false;

        CinematicPlayer player = new(this, cinematic);
        player.Create();
        _cinematicPlayer = player;
    }

    public void StopCinematic()
    {
        CinematicPlayer? player = _cinematicPlayer;
        _cinematicPlayer = null;
        player?.Dispose();
    }
}
