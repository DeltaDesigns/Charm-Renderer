using Arithmic;
using Tiger;
using Tiger.Exporters;
using Tiger.Schema.Activity;
using Tiger.Schema.Animation;
using Tiger.Schema.Entity;

namespace Charm.Renderer;

public sealed class CinematicPlayer : IDisposable
{
    private const double FrameRate = Cinematic.FrameRate;
    private const double Epsilon = 1e-3;
    private static readonly System.Numerics.Quaternion CameraAxis = new(-0.5f, 0.5f, 0.5f, 0.5f);

    private sealed class ActorObject
    {
        public RenderObject Object = null!;
        public Entity Model = null!;
    }

    private sealed class CameraRig
    {
        public SkinningFrames Frames = null!;
        public int Bone;
        public CameraTracks? Tracks;
        public float[] Scratch = Array.Empty<float>();
    }

    private sealed record CamShot(double Start, double End, Task<CameraRig?> Rig);

    private sealed class SceneFrames
    {
        public CinematicScene Scene = null!;
        public Dictionary<CinematicActor, Task<SkinningFrames?>> Actors = new();
        public List<CamShot> Shots = new();

        public bool Ready => Actors.Values.All(x => x.IsCompleted) && Shots.All(x => x.Rig.IsCompleted);
    }

    private readonly CharmRenderer _renderer;
    private readonly Cinematic _cinematic;
    private readonly Dictionary<uint, ActorObject> _actors = new();
    private readonly Dictionary<int, SceneFrames> _scenes = new();
    private int _appliedScene = -1;

    public bool IsPlaying { get; private set; } = true;
    public bool Loop { get; set; } = true;
    public float Speed { get; set; } = 1f;

    public bool FollowCamera { get; set; } = true;
    public bool IsLoading { get; private set; }

    public double Time { get; private set; }
    public double Duration => _cinematic.Seconds;
    public int SceneIndex => Math.Max(0, _appliedScene);
    public Cinematic Cinematic => _cinematic;

    public CinematicPlayer(CharmRenderer renderer, Cinematic cinematic)
    {
        _renderer = renderer;
        _cinematic = cinematic;
    }

    public void Create()
    {
        ObjectChannels channels = new();

        foreach (var actor in _cinematic.Scenes.SelectMany(x => x.Actors).Where(x => !x.IsCamera && x.ModelEntity is not null))
        {
            if (_actors.ContainsKey(actor.ActorHash))
                continue;

            try
            {
                Entity model = FileResourcer.Get().GetFile<Entity>(actor.ModelEntity!).EnsureLoaded();
                if (!model.HasGeometry())
                    continue;

                RenderObject obj = new();
                obj.Create(_renderer.Context, _renderer.World, model);
                obj.Visible = false;
                obj.LoopAnimation = false;
                obj.IsPlaying = false;
                _actors[actor.ActorHash] = new ActorObject { Object = obj, Model = model };

                if (!CharmRenderer.IsBasic)
                    channels.AddObjectChannels(model);
            }
            catch (Exception e)
            {
                Log.Error($"Couldnt create cinematic actor {actor.DisplayName}: {e.Message}");
            }
        }

        _renderer.EntityObjectChannels = channels;
        _renderer.ShouldShowObjectChannels();
    }

    public void Play()
    {
        // at the end, play again from the start
        if (Time >= Duration)
            Time = 0;

        IsPlaying = true;
    }

    public void Pause() => IsPlaying = false;
    public void Seek(double seconds) => Time = Math.Clamp(seconds, 0, Duration);

    public bool Update(double deltaSeconds)
    {
        if (_cinematic.Scenes.Count == 0)
            return false;

        double next = Time;
        if (IsPlaying)
            next += deltaSeconds * Speed;

        if (next >= Duration)
        {
            if (Loop && Duration > 0)
            {
                next %= Duration;
            }
            else
            {
                next = Duration;
                IsPlaying = false;
            }
        }

        int index = SceneAt(next);
        var scene = GetScene(index);
        if (index != _appliedScene && !scene.Ready)
        {
            // hold until animations are loaded
            IsLoading = true;
            return false;
        }

        IsLoading = false;
        Time = next;
        double local = Time - scene.Scene.StartSeconds;

        if (index != _appliedScene)
        {
            ApplyScene(scene, local);
            _appliedScene = index;

            foreach (int old in _scenes.Keys.Where(x => x != index && x != index + 1).ToList())
                _scenes.Remove(old);
        }

        if (index + 1 < _cinematic.Scenes.Count)
            GetScene(index + 1);

        PoseActors(scene, local);
        return PlaceCamera(scene, local);
    }

    private int SceneAt(double time)
    {
        int index = 0;
        for (int i = 0; i < _cinematic.Scenes.Count; i++)
        {
            if (_cinematic.Scenes[i].StartSeconds <= time + Epsilon)
                index = i;
        }

        return index;
    }

    private SceneFrames GetScene(int index)
    {
        if (_scenes.TryGetValue(index, out SceneFrames? existing))
            return existing;

        var scene = _cinematic.Scenes[index];
        SceneFrames frames = new() { Scene = scene };

        foreach (var actor in scene.Actors)
        {
            if (actor.IsCamera || !actor.Plays || actor.Clip is null || !_actors.TryGetValue(actor.ActorHash, out ActorObject? owner))
                continue;

            var model = owner.Model;
            frames.Actors[actor] = Task.Run(() => BuildFrames(actor, model));
        }

        foreach ((var camera, int start, int end) in CinematicExporter.CameraShots(scene))
        {
            var from = (start - scene.StartFrame) / FrameRate;
            var to = (end - scene.StartFrame) / FrameRate;
            frames.Shots.Add(new CamShot(from, to, Task.Run(() => BuildCamera(camera))));
        }

        _scenes[index] = frames;
        return frames;
    }

    private static SkinningFrames? BuildFrames(CinematicActor actor, Entity model)
    {
        try
        {
            EntityRuntimeRig? rig = actor.Rig ?? model.RuntimeRig;
            if (actor.Clip is null || rig is null || model.Skeleton is null)
                return null;

            actor.Clip.LoadAnimation();
            return AnimationSkinning.Build(actor.Clip, rig, model.Skeleton);
        }
        catch (Exception e)
        {
            Log.Error($"Couldnt build the animation {actor.Clip?.Hash} of cinematic actor {actor.DisplayName}: {e.Message}");
            return null;
        }
    }

    private static CameraRig? BuildCamera(CinematicActor camera)
    {
        try
        {
            if (camera.Clip is null || camera.ModelEntity is null)
                return null;

            Entity model = FileResourcer.Get().GetFile<Entity>(camera.ModelEntity).EnsureLoaded();
            EntityRuntimeRig? rig = camera.Rig ?? model.RuntimeRig;
            if (model.Skeleton is null || rig is null)
                return null;

            camera.Clip.LoadAnimation();
            var frames = AnimationSkinning.Build(camera.Clip, rig, model.Skeleton);

            return new CameraRig
            {
                Frames = frames,
                Bone = model.Skeleton.BoneNodes.Count - 1,
                Tracks = camera.Clip.TryReadCamera(),
                Scratch = new float[frames.BoneCount * SkinningFrames.FloatsPerBone]
            };
        }
        catch (Exception e)
        {
            Log.Error($"Couldnt build the camera animation {camera.Clip?.Hash}: {e.Message}");
            return null;
        }
    }

    private void ApplyScene(SceneFrames scene, double local)
    {
        foreach (ActorObject actor in _actors.Values)
        {
            actor.Object.Visible = false;
            actor.Object.SetAnimation(null);
        }

        foreach (CinematicActor actor in scene.Scene.Actors)
        {
            if (actor.IsCamera || !actor.Plays || !_actors.TryGetValue(actor.ActorHash, out ActorObject? owner))
                continue;

            if (scene.Actors.TryGetValue(actor, out Task<SkinningFrames?>? task) && task.Result is { } frames)
            {
                owner.Object.LoopAnimation = false;
                owner.Object.IsPlaying = false;
                owner.Object.SetAnimation(frames, Math.Max(0, local - actor.Start));
            }
        }
    }

    private void PoseActors(SceneFrames scene, double local)
    {
        foreach (CinematicActor actor in scene.Scene.Actors)
        {
            if (actor.IsCamera || !actor.Plays || !_actors.TryGetValue(actor.ActorHash, out ActorObject? owner))
                continue;

            bool present = local >= actor.Start - Epsilon && (actor.Duration <= 0 || local <= actor.Start + actor.Duration + 1 / FrameRate);
            owner.Object.Visible = present;

            if (scene.Actors.ContainsKey(actor))
                owner.Object.AnimationTime = Math.Max(0, local - actor.Start);
        }
    }

    private bool PlaceCamera(SceneFrames scene, double local)
    {
        if (!FollowCamera || _renderer.Camera is null)
            return false;

        CamShot? shot = scene.Shots.LastOrDefault(x => local >= x.Start - Epsilon) ?? scene.Shots.FirstOrDefault();
        if (shot is null || !shot.Rig.IsCompletedSuccessfully || shot.Rig.Result is not { } rig)
            return false;

        var frame = Math.Clamp(local * FrameRate, 0, Math.Max(0, rig.Frames.FrameCount - 1));
        rig.Frames.Sample(frame, false, rig.Scratch);
        var bone = rig.Frames.RigBoneTransform(rig.Bone);

        var focal = rig.Tracks?.FocalLength((int)Math.Round(frame)) is > 0 and < 2000 and float value ? value : 35f;
        _renderer.Camera.FollowBone(bone.Translation, System.Numerics.Quaternion.Normalize(bone.Rotation * CameraAxis), VerticalFov(focal, _renderer.Camera.AspectRatio));
        return true;
    }

    private static float VerticalFov(float focalLength, float aspect)
    {
        if (!float.IsFinite(aspect) || aspect <= 0)
            aspect = 16f / 9f;

        var horizontal = CinematicExporter.SensorWidth / (2 * focalLength);
        return (float)(2 * Math.Atan(horizontal / aspect) * 180 / Math.PI);
    }

    public void Dispose()
    {
        var objects = _actors.Values.Select(x => x.Object).ToHashSet();
        lock (_renderer.World.WorldLock)
            _renderer.World.RenderObjects = new Queue<RenderObject>(_renderer.World.RenderObjects.Where(x => !objects.Contains(x)));

        foreach (RenderObject obj in objects)
            obj.Dispose();

        _actors.Clear();
        _scenes.Clear();
    }
}
