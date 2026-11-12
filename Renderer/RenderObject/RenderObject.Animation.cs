using Arithmic;
using SharpDX;
using SharpDX.Direct3D11;
using Tiger;
using Tiger.Schema.Animation;
using Tiger.Schema.Entity;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace Charm.Renderer;

public partial class RenderObject
{
    // Animation
    public bool IsPlaying = true;
    public bool LoopAnimation = true;
    public bool AutoPlay;
    public bool ReachedEnd { get; private set; }
    public float AnimationSpeed = 1f;
    public float LayerWeight = 0.5f;


    public bool IsAnimating => _skinning != null;
    public bool HasLayer => _layer != null;
    public double AnimationDuration => _skinning?.Duration ?? 0;

    public double AnimationTime
    {
        get => _time;
        set
        {
            _time = Math.Max(0, value);
            ReachedEnd = false;
            _poseDirty = true;
        }
    }


    public Entity? AnimationEntity;
    public RenderObject? AnimationSource;
    public List<Animation>? OverrideAnimations;
    public TigerHash? WeaponAnimID;

    internal Entity? AnimationOwner => AnimationEntity ?? Entity;

    // the animation rig holds more bones than this object, the object's bones are the last ones (first person rig + weapon)
    public bool AnimatesSubset => AnimationEntity?.Skeleton != null && Entity?.Skeleton != null
        && AnimationEntity.Skeleton.GetBoneNodes().Count != Entity.Skeleton.GetBoneNodes().Count;

    public bool CanAnimate
    {
        get
        {
            if (AnimationSource != null)
                return false;

            Entity? owner = AnimationOwner;
            if (owner?.Skeleton == null || owner.RuntimeRig == null || Entity?.Skeleton == null)
                return false;

            return _meshes.Any(x => x.HasSkinWeights || (AnimatesSubset && x.Material?.Skinned == true));
        }
    }

    private RenderObject PoseSource => AnimationSource?.PoseSource ?? this;
    private float[]? BoneRows => PoseSource._boneRows;
    private int PoseVersion => PoseSource._poseVersion;

    private SkinningFrames? _skinning;   // the clip that is playing
    private SkinningFrames? _layer;      // optional clip blended over it
    private Buffer? _boneBuffer;
    private ShaderResourceView? _boneSRV;
    private float[]? _boneRows;
    private double _time;                // seconds
    private int _lastTimeFrame = -1;
    private int _lastUploadFrame = -1;
    private volatile bool _poseDirty;
    private List<Tiger.Schema.Animation.Animation>? _animations;
    private int _animationIndex = -1;
    private readonly object _animationLock = new();
    private bool _hasBaseRequest;
    private bool _hasLayerRequest;
    private SkinningFrames? _baseRequest, _layerRequest;
    private bool? _baseLoopRequest;
    private double? _baseStartTimeRequest;
    private List<AnimationStep>? _sequenceRequest;
    private readonly Queue<AnimationStep> _sequence = new(); // clips that play once the current one ends


    private readonly Dictionary<FileHash, string> _animationNames = new();

    public string? GetAnimationName(Tiger.Schema.Animation.Animation animation)
    {
        GetAvailableAnimations();
        return _animationNames.GetValueOrDefault(animation.Hash);
    }

    public sealed record AnimationEntry(Tiger.Schema.Animation.Animation Animation, int? Row, string? Name);

    private List<AnimationEntry>? _animationEntries;

    public IReadOnlyList<AnimationEntry> GetAnimationEntries()
    {
        if (_animationEntries != null)
            return _animationEntries;

        var animations = GetAvailableAnimations();
        var context = GetLayerContext();

        List<AnimationEntry> entries = new();
        foreach (var animation in animations)
        {
            var found = context?.EntriesOf(animation.Hash).ToList() ?? new();
            if (found.Count == 0)
            {
                entries.Add(new AnimationEntry(animation, null, _animationNames.GetValueOrDefault(animation.Hash)));
                continue;
            }

            foreach (var entry in found)
                entries.Add(new AnimationEntry(animation, entry.Row, entry.Names.Count > 0 ? entry.DisplayName : null));
        }

        _animationEntries = entries;
        return entries;
    }

    // all the names a clip is played under
    public string? GetAnimationLabel(Tiger.Schema.Animation.Animation animation)
    {
        var names = GetAnimationEntries().Where(x => x.Animation.Hash == animation.Hash && x.Name != null).Select(x => x.Name!).Distinct().ToList();
        return names.Count > 0 ? string.Join(" | ", names) : null;
    }

    // call after changing AnimationEntity or OverrideAnimations
    public void ResetAvailableAnimations()
    {
        _animations = null;
        _animationEntries = null;
        _animationNames.Clear();
        _animationIndex = -1;
        _utilityBone = -2;
        lock (_trackLayersLock)
        {
            _layerContext = null;
            _layerContextRead = false;
            _trackClipFrames.Clear();
        }
    }

    public IReadOnlyList<Tiger.Schema.Animation.Animation> GetAvailableAnimations()
    {
        if (_animations != null)
            return _animations;

        if (OverrideAnimations != null)
        {
            _animations = OverrideAnimations.Where(x => x != null && x.Hash.IsValid()).DistinctBy(x => x.Hash).ToList();
            return _animations;
        }

        Entity? owner = AnimationOwner;
        Log.Debug($"Entity {owner?.Hash}, Rig {owner?.RuntimeRig?.Hash}, Skele {owner?.Skeleton?.Hash}");

        // animations with no matching control groups cant play
        RigProgram? program = null;
        if (owner?.RuntimeRig != null && owner.Skeleton != null)
            program = new RigProgram(owner.RuntimeRig, owner.Skeleton);


        var animations = new List<Tiger.Schema.Animation.Animation>();
        int unplayable = 0;
        if (owner?.Animations != null)
        {
            HashSet<FileHash> seen = new();
            foreach (EntityAnimations entityAnimations in owner.Animations)
            {
                entityAnimations.GetAllAnimations();

                Dictionary<FileHash, List<string>>? used = null;
                Dictionary<FileHash, List<string>>? names = null;
                if (AnimatesSubset && WeaponAnimID != null)
                {
                    try
                    {
                        used = entityAnimations.GetWeaponAnimations(WeaponAnimID);
                        names = used;
                    }
                    catch (Exception e)
                    {
                        Log.Warning($"Couldnt read the weapon animation selector: {e.Message}");
                    }
                }
                else
                {
                    try
                    {
                        names = entityAnimations.GetEntityAnimations();
                    }
                    catch (Exception e)
                    {
                        Log.Warning($"Couldnt read the entity animation names: {e.Message}");
                    }
                }

                foreach (var animation in entityAnimations.AnimationTags)
                {
                    if (used != null && !used.ContainsKey(animation.Hash))
                        continue;

                    if (!seen.Add(animation.Hash))
                        continue;

                    if (program != null && program.CompatibleControlCount(animation.TagData.RigComponents) == 0)
                    {
                        unplayable++;
                        continue;
                    }

                    animations.Add(animation);

                    if (names != null && names.TryGetValue(animation.Hash, out var clipNames) && clipNames.Count > 0)
                        _animationNames[animation.Hash] = clipNames[0];
                }

                if (used != null)
                    Log.Debug($"Weapon tag {WeaponAnimID} uses {used.Count} of {entityAnimations.AnimationTags.Count} animations");
            }
        }

        if (unplayable > 0)
            Log.Info($"Skipped {unplayable} animations with no control groups matching rig {owner?.RuntimeRig?.Hash}");

        _animations = animations.OrderBy(x => x.TagData.LayerType).ThenBy(x => x.Hash).ToList();
        return _animations;
    }

    public SkinningFrames? BuildAnimation(Tiger.Schema.Animation.Animation animation, int? row = null)
    {
        var frames = BuildClip(animation);
        if (frames != null)
            AttachTrackLayers(frames, animation, row);

        return frames;
    }

    private SkinningFrames? BuildClip(Tiger.Schema.Animation.Animation animation)
    {
        if (!CanAnimate)
        {
            Log.Info("This object has no rig to animate");
            return null;
        }

        animation.LoadAnimation();
        Entity owner = AnimationOwner!;
        var frames = AnimatesSubset
            ? AnimationSkinning.BuildWeapon(animation, owner.RuntimeRig!, owner.Skeleton!, Entity.Skeleton!, GetWeaponPoints())
            : AnimationSkinning.Build(animation, owner.RuntimeRig!, owner.Skeleton!);

        Log.Info($"Playing animation {animation.Hash}, {frames.FrameCount} frames");
        return frames;
    }

    private List<S808081A9>? _weaponPoints;

    public List<Entity>? WeaponParts;

    // the points the first person hands go on
    private List<S808081A9> GetWeaponPoints()
    {
        if (_weaponPoints != null)
            return _weaponPoints;

        var parts = WeaponParts ?? (Entity != null ? new List<Entity> { Entity } : new List<Entity>());
        _weaponPoints = Entity.MergeWeaponPoints(parts);
        return _weaponPoints;
    }

    private bool DrawsFirstPersonRig(CharmRenderer renderer) => renderer.Viewport.ShowFirstPerson && AnimatesSubset && PoseSource._skinning != null;

    private int _utilityBone = -2;
    internal bool TryGetFirstPersonCamera(CharmRenderer renderer, out System.Numerics.Vector3 position, out System.Numerics.Quaternion rotation)
    {
        position = default;
        rotation = System.Numerics.Quaternion.Identity;

        UpdateAnimation(renderer);
        if (!DrawsFirstPersonRig(renderer))
            return false;

        var frames = PoseSource._skinning!;
        if (_utilityBone == -2)
            _utilityBone = AnimationOwner?.Skeleton?.GetBoneNodes().FindIndex(x => x.Hash.Hash32 == 0x9EF0E980) ?? -1;

        if (_utilityBone < 0 || _utilityBone >= frames.RigBoneCount)
            return false;

        var bone = frames.RigBoneTransform(_utilityBone);
        var objectRotation = GlobalTransforms[0].Quaternion.ToQuat() * TransformOffset.Quaternion.ToQuat();
        var objectPosition = GlobalTransforms[0].Position + TransformOffset.Position;
        float scale = GlobalTransforms[0].Scale.X * TransformOffset.Scale.X;

        position = System.Numerics.Vector3.Transform(bone.Translation * scale, objectRotation) + new System.Numerics.Vector3(objectPosition.X, objectPosition.Y, objectPosition.Z);
        rotation = System.Numerics.Quaternion.Normalize(objectRotation * bone.Rotation);

        return true;
    }

    public void SetAnimation(SkinningFrames? frames)
    {
        lock (_animationLock)
        {
            _hasBaseRequest = true;
            _baseRequest = frames;
            _baseLoopRequest = null;
            _baseStartTimeRequest = null;
            _sequenceRequest = null;
            _hasActionRequest = false;
        }
        ReachedEnd = false;
    }

    public void SetAnimation(SkinningFrames? frames, double startTime)
    {
        SetAnimation(frames);
        lock (_animationLock)
            _baseStartTimeRequest = startTime;
    }

    #region Weapon layers
    private readonly object _trackLayersLock = new();
    private WeaponLayerContext? _layerContext;
    private bool _layerContextRead;
    private readonly LayerInputs _layerInputs = new();
    private readonly Dictionary<FileHash, SkinningFrames?> _trackClipFrames = new();

    private WeaponLayerContext? GetLayerContext()
    {
        if (!AnimatesSubset || WeaponAnimID == null || AnimationOwner == null)
            return null;

        lock (_trackLayersLock)
        {
            if (!_layerContextRead)
            {
                _layerContextRead = true;
                _layerContext = WeaponLayerContext.Create(AnimationOwner, WeaponAnimID);
            }
            return _layerContext;
        }
    }

    private void AttachTrackLayers(SkinningFrames frames, Tiger.Schema.Animation.Animation animation, int? row)
    {
        try
        {
            WeaponLayerContext? context = GetLayerContext();
            if (context == null)
                return;
            row ??= context.RowOf(animation.Hash);

            var clips = context.ForRow(row ?? -1);
            List<(SkinningFrames Frames, WeaponLayerClip Layer)> layers = new();

            foreach (var clip in clips)
            {
                if (TrackClipFrames(clip.Clip) is SkinningFrames built)
                    layers.Add((built, clip));
            }

            frames.TrackLayers = layers.Count > 0 ? layers : null;
            frames.LayerInputs = _layerInputs;
        }
        catch (Exception e)
        {
            Log.Warning($"Couldnt read the layer tracks of {animation.Hash}: {e.Message}");
        }
    }

    private SkinningFrames? TrackClipFrames(Tiger.Schema.Animation.Animation clip)
    {
        lock (_trackLayersLock)
        {
            if (_trackClipFrames.TryGetValue(clip.Hash, out var cached))
                return cached;
        }

        SkinningFrames? built = BuildClip(clip);
        lock (_trackLayersLock)
        {
            _trackClipFrames.TryAdd(clip.Hash, built);
            return _trackClipFrames[clip.Hash];
        }
    }
    #endregion

    #region Actions
    private WeaponActions? _weaponActions;
    private bool _weaponActionsRead;
    private List<(SkinningFrames Frames, float Chance)>? _actionChoices;
    private float _actionLoopBlend;
    private bool _hasActionRequest;
    private List<(SkinningFrames Frames, float Chance)>? _actionRequest;
    private float _actionBlendRequest, _actionLoopBlendRequest;
    private SkinningFrames? _fadeFrom;
    private double _fadeFromTime, _fadeElapsed, _fadeDuration;
    private readonly Random _actionRandom = new();

    public bool IsPlayingAction => _actionChoices != null;

    public WeaponActions? GetWeaponActions()
    {
        if (_weaponActionsRead)
            return _weaponActions;

        _weaponActionsRead = true;
        if (!AnimatesSubset || WeaponAnimID == null || AnimationOwner?.Animations == null)
            return null;

        foreach (EntityAnimations animations in AnimationOwner.Animations)
        {
            try
            {
                var actions = animations.GetWeaponActions(WeaponAnimID);
                if (actions?.Actions.Count > 0)
                {
                    _weaponActions = actions;
                    break;
                }
            }
            catch (Exception e)
            {
                Log.Warning($"Couldnt read the weapon actions: {e.Message}");
            }
        }
        return _weaponActions;
    }

    public void PlayAction(List<(SkinningFrames Frames, float Chance)> choices, float blendIn, float loopBlend)
    {
        lock (_animationLock)
        {
            _hasActionRequest = true;
            _actionRequest = choices;
            _actionBlendRequest = blendIn;
            _actionLoopBlendRequest = loopBlend;
            _hasBaseRequest = false;
        }
        ReachedEnd = false;
    }

    private SkinningFrames PickActionClip()
    {
        var choices = _actionChoices!;
        float total = choices.Sum(x => Math.Max(x.Chance, 0f));
        float roll = (float)_actionRandom.NextDouble() * total;
        foreach (var (frames, chance) in choices)
        {
            roll -= Math.Max(chance, 0f);
            if (roll <= 0f)
                return frames;
        }
        return choices[^1].Frames;
    }

    private void StartActionClip(CharmRenderer renderer, SkinningFrames next, float blend)
    {
        if (_skinning != null && blend > 0f)
        {
            _fadeFrom = _skinning;
            _fadeFromTime = _time;
            _fadeElapsed = 0;
            _fadeDuration = blend;
        }
        else
        {
            _fadeFrom = null;
        }

        StartAnimation(renderer, next);
        LoopAnimation = false;
        IsPlaying = true;
    }

    private void UpdateFade(SkinningFrames frames, double deltaSeconds)
    {
        if (_fadeFrom != null)
        {
            _fadeElapsed += deltaSeconds;
            _fadeFromTime += deltaSeconds;
            if (_fadeElapsed >= _fadeDuration)
                _fadeFrom = null;
            _poseDirty = true;
        }

        frames.FadeFrom = _fadeFrom;
        frames.FadeFromFrame = _fadeFrom == null ? 0 : _fadeFromTime * _fadeFrom.FrameRate;
        frames.FadeAmount = _fadeFrom == null || _fadeDuration <= 0 ? 1f : (float)Math.Clamp(_fadeElapsed / _fadeDuration, 0, 1);
    }
    #endregion

    public void PlaySequence(IReadOnlyList<AnimationStep> steps)
    {
        if (steps.Count == 0)
        {
            SetAnimation(null);
            return;
        }

        lock (_animationLock)
        {
            _hasBaseRequest = true;
            _baseRequest = steps[0].Frames;
            _baseLoopRequest = steps[0].Loop;
            _baseStartTimeRequest = null;
            _sequenceRequest = steps.Skip(1).ToList();
        }
    }

    public void SetLayer(SkinningFrames? frames)
    {
        lock (_animationLock)
        {
            _hasLayerRequest = true;
            _layerRequest = frames;
        }
    }

    private int _poseVersion;
    public void MarkPoseDirty() => _poseDirty = true;
    public int PlayNextAnimation(CharmRenderer renderer, bool previous = false, int? currentIndex = null)
    {
        var animations = GetAnimationEntries();
        int count = animations.Count;
        if (count == 0)
            return -1;

        if (currentIndex.HasValue)
            _animationIndex = currentIndex.Value;

        int step = previous ? -1 : 1;
        if (_animationIndex < 0 || _animationIndex >= count)
            _animationIndex = previous ? 0 : -1;

        for (int attempt = 0; attempt < count; attempt++)
        {
            _animationIndex = ((_animationIndex + step) % count + count) % count;
            var entry = animations[_animationIndex];

            SkinningFrames? frames = BuildAnimation(entry.Animation, entry.Row);
            if (frames == null)
            {
                Log.Warning($"Skipping animation {entry.Animation.Hash}");
                continue;
            }

            SetAnimation(frames);
            renderer.Viewport.AnimationStatusText.Text = $"{frames.FrameCount} frames, {frames.Duration:0.00} s";
            return _animationIndex;
        }

        return -1;
    }

    private void StartAnimation(CharmRenderer renderer, SkinningFrames frames)
    {
        // a different skeleton size needs new buffers, and a layer made for another size no longer fits
        if (_boneBuffer == null || _boneRows == null || _boneRows.Length != frames.BoneCount * SkinningFrames.FloatsPerBone)
        {
            ReleaseBoneBuffer();

            int rows = frames.BoneCount * 3;
            _boneBuffer = new Buffer(renderer.Device, new BufferDescription
            {
                SizeInBytes = rows * 16,
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ShaderResource,
                CpuAccessFlags = CpuAccessFlags.Write,
                OptionFlags = ResourceOptionFlags.BufferStructured,
                StructureByteStride = 16,
            });
            _boneSRV = new ShaderResourceView(renderer.Device, _boneBuffer);
            _boneRows = new float[frames.BoneCount * SkinningFrames.FloatsPerBone];
            _layer = null;
        }

        _time = 0;
        ReachedEnd = false;
        _lastTimeFrame = -1;
        _lastUploadFrame = -1;
        _poseDirty = true;
        _skinning = frames;

        foreach (var mesh in _meshes)
            mesh.BoneRowsSRV = _boneSRV;
    }

    public void StopAnimation()
    {
        _skinning = null;
        _layer = null;
        foreach (var mesh in _meshes)
            mesh.BoneRowsSRV = null;

        ReleaseBoneBuffer();
    }

    private void ReleaseBoneBuffer()
    {
        _boneSRV?.Dispose();
        _boneBuffer?.Dispose();
        _boneSRV = null;
        _boneBuffer = null;
        _boneRows = null;
    }

    private void ApplyAnimationRequests(CharmRenderer renderer)
    {
        bool hasBase, hasLayer, hasAction;
        SkinningFrames? newBase, newLayer;
        bool? baseLoop;
        double? baseStartTime;
        List<AnimationStep>? sequence;
        List<(SkinningFrames Frames, float Chance)>? action;
        float actionBlend, actionLoopBlend;

        lock (_animationLock)
        {
            hasAction = _hasActionRequest;
            action = _actionRequest;
            actionBlend = _actionBlendRequest;
            actionLoopBlend = _actionLoopBlendRequest;

            _hasActionRequest = false;
            _actionRequest = null;

            hasBase = _hasBaseRequest;
            hasLayer = _hasLayerRequest;
            newBase = _baseRequest;
            newLayer = _layerRequest;
            baseLoop = _baseLoopRequest;
            baseStartTime = _baseStartTimeRequest;
            sequence = _sequenceRequest;

            _baseStartTimeRequest = null;
            _hasBaseRequest = _hasLayerRequest = false;
            _baseRequest = _layerRequest = null;
            _baseLoopRequest = null;
            _sequenceRequest = null;
        }

        if (hasAction)
        {
            _sequence.Clear();
            _actionChoices = action is { Count: > 0 } ? action : null;
            _actionLoopBlend = actionLoopBlend;

            if (_actionChoices != null)
                StartActionClip(renderer, PickActionClip(), actionBlend);
        }

        if (hasBase)
        {
            _actionChoices = null;
            _fadeFrom = null;
            _sequence.Clear();
            if (newBase == null)
            {
                StopAnimation();
            }
            else
            {
                StartAnimation(renderer, newBase);
                if (baseStartTime.HasValue)
                    _time = Math.Max(0, baseStartTime.Value);

                if (baseLoop.HasValue)
                {
                    LoopAnimation = baseLoop.Value;
                    IsPlaying = true;
                }

                foreach (var step in sequence ?? [])
                    _sequence.Enqueue(step);
            }
        }

        if (hasLayer)
        {
            if (newLayer == null || _skinning == null)
            {
                _layer = null;
            }
            else if (newLayer.BoneCount == _skinning.BoneCount)
            {
                _layer = newLayer;
            }
            else
            {
                Log.Warning("The layer animation was made for a different skeleton and was ignored");
                _layer = null;
            }
            _poseDirty = true;
        }
    }

    private void UpdateAnimation(CharmRenderer renderer)
    {
        if (FirstPersonRigSource != null)
        {
            UpdateFirstPersonHands(renderer);
            return;
        }

        if (AnimationSource != null)
        {
            AnimationSource.UpdateAnimation(renderer);
            foreach (var mesh in _meshes)
                mesh.BoneRowsSRV = PoseSource._boneSRV;
            return;
        }

        ApplyAnimationRequests(renderer);

        if (_skinning == null || _boneBuffer == null || _boneRows == null)
            return;

        int frameIndex = renderer.FrameIndex;
        if (frameIndex != _lastTimeFrame)
        {
            _lastTimeFrame = frameIndex;
            if (IsPlaying)
                AdvanceTime(renderer.DeltaTime);

            if (!LoopAnimation && _time >= AnimationDuration && _sequence.TryDequeue(out AnimationStep next))
            {
                StartAnimation(renderer, next.Frames);
                LoopAnimation = next.Loop;
                IsPlaying = true;
            }

            if (_actionChoices != null && ReachedEnd)
                StartActionClip(renderer, PickActionClip(), _actionLoopBlend);

            UpdateFade(_skinning!, IsPlaying ? renderer.DeltaTime * AnimationSpeed : 0);
        }

        var viewport = renderer.Viewport;
        if (_layerInputs.Walk != viewport.LayerWalkWeight || _layerInputs.Run != viewport.LayerRunWeight || _layerInputs.Sprint != viewport.LayerSprintWeight)
        {
            _layerInputs.Walk = viewport.LayerWalkWeight;
            _layerInputs.Run = viewport.LayerRunWeight;
            _layerInputs.Sprint = viewport.LayerSprintWeight;
            _poseDirty = true;
        }

        if (_skinning.UseTrackLayers != viewport.UseWeaponLayers || _skinning.AnchorToRig != viewport.ShowFirstPerson
            || _skinning.UseHandConstraints != viewport.HandConstraints)
        {
            _skinning.UseTrackLayers = viewport.UseWeaponLayers;
            _skinning.AnchorToRig = viewport.ShowFirstPerson;
            _skinning.UseHandConstraints = viewport.HandConstraints;
            _poseDirty = true;
        }

        if (frameIndex == _lastUploadFrame && !_poseDirty)
            return;

        _lastUploadFrame = frameIndex;
        _poseDirty = false;

        double frame = _time * _skinning.FrameRate;
        if (_layer != null && LayerWeight > 0f)
            SkinningFrames.Blend(_skinning, frame, _layer, _time * _layer.FrameRate, LayerWeight, LoopAnimation, _boneRows);
        else
            _skinning.Sample(frame, LoopAnimation, _boneRows);

        _poseVersion++;

        DataBox dataBox = renderer.Context.MapSubresource(_boneBuffer, 0, MapMode.WriteDiscard, MapFlags.None);
        try
        {
            Utilities.Write(dataBox.DataPointer, _boneRows, 0, _boneRows.Length);
        }
        finally
        {
            renderer.Context.UnmapSubresource(_boneBuffer, 0);
        }
    }

    private void AdvanceTime(double deltaSeconds)
    {
        _time += deltaSeconds * AnimationSpeed;

        double duration = AnimationDuration;
        if (duration <= 0)
            return;

        if (LoopAnimation && !(AutoPlay && _sequence.Count == 0))
        {
            _time %= duration;
            if (_time < 0)
                _time += duration;
        }
        else if (_time >= duration)
        {
            _time = duration;
            IsPlaying = false;
            ReachedEnd = true;
        }
    }

    public bool TryGetBoneMotion(CharmRenderer renderer, int bone, out System.Numerics.Matrix4x4 motion)
    {
        motion = System.Numerics.Matrix4x4.Identity;

        UpdateAnimation(renderer);

        RenderObject posed = PoseSource;
        if (posed._skinning == null || posed._boneRows == null || bone < 0 || (bone + 1) * SkinningFrames.FloatsPerBone > posed._boneRows.Length)
            return false;

        int o = bone * SkinningFrames.FloatsPerBone;
        float[] r = posed._boneRows;
        motion = new System.Numerics.Matrix4x4(
            r[o + 0], r[o + 4], r[o + 8], 0,
            r[o + 1], r[o + 5], r[o + 9], 0,
            r[o + 2], r[o + 6], r[o + 10], 0,
            r[o + 3], r[o + 7], r[o + 11], 1);
        return true;
    }

    private (float X, float Y, float Z) GetBonePosition(int index)
    {
        var t = Bones[index].DefaultObjectSpaceTransform.Translation;

        RenderObject posed = PoseSource;
        float[]? r = posed._boneRows;
        if (posed._skinning == null || r == null || (index + 1) * SkinningFrames.FloatsPerBone > r.Length)
            return (t.X, t.Y, t.Z);

        int o = index * SkinningFrames.FloatsPerBone;
        return (
            r[o + 0] * t.X + r[o + 1] * t.Y + r[o + 2] * t.Z + r[o + 3],
            r[o + 4] * t.X + r[o + 5] * t.Y + r[o + 6] * t.Z + r[o + 7],
            r[o + 8] * t.X + r[o + 9] * t.Y + r[o + 10] * t.Z + r[o + 11]);
    }

}

public readonly record struct AnimationStep(SkinningFrames Frames, bool Loop);
