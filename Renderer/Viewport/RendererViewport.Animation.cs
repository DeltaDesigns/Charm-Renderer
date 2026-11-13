using System.Numerics;
using System.Windows;
using System.Windows.Controls;
using Tiger.Schema.Animation;
using Tiger.Schema.Entity;
using Animation = Tiger.Schema.Animation.Animation;

namespace Charm.Renderer;

// Animation playback controls of the object panel
public partial class RendererViewport
{
    private RenderObject? _animationObject;
    private bool _updatingAnimationUI;
    private int _animationRequest;
    private int _layerRequest;

    private RenderObject? FindAnimatableObject()
    {
        if (Renderer?.World is null)
            return null;

        lock (Renderer.World.WorldLock)
        {
            foreach (RenderObject renderObject in Renderer.World.RenderObjects)
            {
                if (!renderObject.IsChild && renderObject.MeshType == MeshType.Normal && renderObject.CanAnimate)
                    return renderObject;
            }
        }

        return null;
    }

    private void UpdateAnimationPanel()
    {
        RenderObject? target = FindAnimatableObject();
        if (!ReferenceEquals(target, _animationObject))
        {
            _animationObject = target;
            if (target is not null)
                target.AutoPlay = AnimationAutoPlayToggle.IsChecked == true;
            FillAnimationLists();
        }

        if (target != null && target.AutoPlay && target.ReachedEnd && !target.IsPlaying)
            StepAnimation(false);

        AnimationExpander.Visibility = target is null || target.GetAvailableAnimations().Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ExportAnimationsExpander.Visibility = _exportAnimationsAvailable ? AnimationExpander.Visibility : Visibility.Collapsed;
        if (target is null || !AnimationExpander.IsExpanded)
            return;

        _updatingAnimationUI = true;
        try
        {
            double duration = target.AnimationDuration;
            AnimationTimeSlider.IsEnabled = target.IsAnimating;
            AnimationTimeSlider.Maximum = Math.Max(duration, 0.0001);
            if (!AnimationTimeSlider.IsMouseCaptureWithin)
                AnimationTimeSlider.Value = Math.Min(target.AnimationTime, AnimationTimeSlider.Maximum);

            AnimationCurTimeText.Text = target.IsAnimating ? $"{target.AnimationTime:0.00} s" : "";
            AnimationDurationText.Text = target.IsAnimating ? $"{duration:0.00} s" : "";
            AnimationPlayToggle.IsChecked = target.IsPlaying;
            AnimationLoopToggle.IsChecked = target.LoopAnimation;
            AnimationLayerWeightSlider.IsEnabled = target.HasLayer;
        }
        finally
        {
            _updatingAnimationUI = false;
        }
    }

    private void FillAnimationLists()
    {
        _updatingAnimationUI = true;
        try
        {
            AnimationCombo.ItemsSource = CreateAnimationItems();
            AnimationCombo.SelectedIndex = 0;
            AnimationLayerCombo.ItemsSource = CreateAnimationItems();
            AnimationLayerCombo.SelectedIndex = 0;
            AnimationStatusText.Text = "";
            FillExportAnimations();
            FillActions();

            bool firstPerson = _animationObject?.AnimatesSubset == true;
            AnimationRigToggle.Visibility = firstPerson ? Visibility.Visible : Visibility.Collapsed;

            bool isWeapon = firstPerson && _animationObject?.WeaponAnimID != null;
            AnimationLayerWeights.Visibility = isWeapon ? Visibility.Visible : Visibility.Collapsed;

            if (!firstPerson)
                AnimationRigToggle.IsChecked = false;
        }
        finally
        {
            _updatingAnimationUI = false;
        }
    }

    #region Actions
    private WeaponAction? _playingAction;
    private int _actionRequest;
    private void FillActions()
    {
        // could be useful later but a lot of actions just have 1 clip which can just be played from the anim list isntead
        AnimationActionRow.Visibility = Visibility.Collapsed;
        return;

        var actions = _animationObject?.GetWeaponActions();
        AnimationActionRow.Visibility = actions is { Actions.Count: > 1 } ? Visibility.Visible : Visibility.Collapsed;

        var items = new List<ComboBoxItem> { new() { Content = "None", Tag = null } };
        if (actions != null)
        {
            foreach (var action in actions.Actions.OrderBy(x => x.Name))
                items.Add(new ComboBoxItem { Content = action.Name, Tag = action });
        }

        ActionCombo.ItemsSource = items;
        ActionCombo.SelectedIndex = 0;
        ActionSetCombo.ItemsSource = null;
        _playingAction = null;
    }

    private void ActionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingAnimationUI)
            return;

        var action = (ActionCombo.SelectedItem as ComboBoxItem)?.Tag as WeaponAction;
        _updatingAnimationUI = true;
        try
        {
            ActionSetCombo.ItemsSource = action?.Sets.Select((set, i) => new ComboBoxItem
            {
                Content = $"{i + 1} ({set.Count})",
                Tag = i,
                ToolTip = string.Join(Environment.NewLine, set.Select(x => $"{x.Clip.Hash}: {x.Chance * 100:0.#}%")),
            }).ToList();

            ActionSetCombo.SelectedIndex = action == null ? -1 : 0;
        }
        finally
        {
            _updatingAnimationUI = false;
        }

        LoadSelectedAction();
    }

    private void ActionSetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingAnimationUI)
            return;

        LoadSelectedAction();
    }

    private async void LoadSelectedAction()
    {
        RenderObject? target = _animationObject;
        var actions = target?.GetWeaponActions();
        if (target is null || actions is null)
            return;

        int request = ++_actionRequest;
        if ((ActionCombo.SelectedItem as ComboBoxItem)?.Tag is not WeaponAction action || ActionSetCombo.SelectedItem is not ComboBoxItem { Tag: int set } || set >= action.Sets.Count)
        {
            if (_playingAction != null)
                target.SetAnimation(null);

            _playingAction = null;
            return;
        }

        var choices = await Task.Run(() => action.Sets[set]
            .Select(x => (Frames: target.BuildAnimation(x.Clip, x.Row), x.Chance))
            .Where(x => x.Frames != null)
            .Select(x => (x.Frames!, x.Chance))
            .ToList());

        if (request != _actionRequest || choices.Count == 0)
            return;

        float blendIn = actions.BlendTime(_playingAction, action);
        float loopBlend = actions.BlendTime(action, action);

        _playingAction = action;
        target.IsPlaying = true;
        target.PlayAction(choices, blendIn, loopBlend);
    }
    #endregion

    #region Export animations
    private bool _exportAnimationsAvailable;
    private readonly List<AnimationToggleVM> _exportAnimationToggles = new();
    private bool _updatingExportAnimations;

    private void FillExportAnimations()
    {
        _exportAnimationToggles.Clear();
        if (_animationObject?.AnimationOwner is { } owner)
        {
            var animations = _animationObject.GetAvailableAnimations();
            animations = animations.OrderBy(x => x.TagData.LayerType).ThenBy(x => x.Hash).ToList();
            for (int i = 0; i < animations.Count; i++)
            {
                var anim = animations[i];
                string label = _animationObject.GetAnimationLabel(anim) ?? anim.Hash.ToString();
                var toggle = new AnimationToggleVM(anim.Hash, $"{i + 1}: {label} - {anim.TagData.LayerType}", !Tiger.Exporters.AnimationExportSelection.IsExcluded(owner.Hash, anim.Hash));
                toggle.CheckedChanged += () => Tiger.Exporters.AnimationExportSelection.SetExcluded(owner.Hash, toggle.Hash, !toggle.IsChecked);
                toggle.CheckedChanged += UpdateExportAnimationsCount;
                _exportAnimationToggles.Add(toggle);
            }
        }

        ExportAnimations.ItemsSource = null;
        ExportAnimations.ItemsSource = _exportAnimationToggles;
        UpdateExportAnimationsCount();
    }

    private void UpdateExportAnimationsCount()
    {
        if (_updatingExportAnimations)
            return;

        ExportAnimationsCountText.Text = $"{_exportAnimationToggles.Count(x => x.IsChecked)}/{_exportAnimationToggles.Count}";
    }

    private void SetAllExportAnimations(Func<AnimationToggleVM, bool> isChecked)
    {
        _updatingExportAnimations = true;
        try
        {
            foreach (var toggle in _exportAnimationToggles)
                toggle.IsChecked = isChecked(toggle);
        }
        finally
        {
            _updatingExportAnimations = false;
        }
        UpdateExportAnimationsCount();
    }

    private void ExportAnimation_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == 0)
            return;

        if (sender is System.Windows.Controls.Primitives.ToggleButton { DataContext: AnimationToggleVM selected })
        {
            SetAllExportAnimations(toggle => ReferenceEquals(toggle, selected));
            e.Handled = true;
        }
    }

    private void PreviewExportAnimation_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AnimationToggleVM toggle || _animationObject is null)
            return;

        _animationObject.IsPlaying = true;
        foreach (var item in AnimationCombo.Items)
        {
            if (item is ComboBoxItem { Tag: Animation animation } && animation.Hash == toggle.Hash)
            {
                if (ReferenceEquals(AnimationCombo.SelectedItem, item))
                    LoadSelectedAnimation();
                else
                    AnimationCombo.SelectedItem = item;
                return;
            }
        }
    }

    private void SelectAllExportAnimations_Click(object sender, RoutedEventArgs e) => SetAllExportAnimations(_ => true);

    private void SelectNoExportAnimations_Click(object sender, RoutedEventArgs e) => SetAllExportAnimations(_ => false);
    #endregion

    private List<ComboBoxItem> CreateAnimationItems()
    {
        var items = new List<ComboBoxItem> { new() { Content = "None", Tag = null } };
        if (_animationObject is null)
            return items;

        var entries = _animationObject.GetAnimationEntries();
        for (int i = 0; i < entries.Count; i++)
        {
            string label = entries[i].Name ?? entries[i].Animation.Hash.ToString();
            items.Add(new ComboBoxItem { Content = $"{i + 1}: {label}-{entries[i].Animation.TagData.LayerType}", Tag = entries[i] });
        }

        return items;
    }

    private void AnimationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingAnimationUI)
            return;

        LoadSelectedAnimation();
    }

    private void AnimationLayerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingAnimationUI)
            return;

        LoadSelectedLayer();
    }

    private async void LoadSelectedAnimation()
    {
        RenderObject? target = _animationObject;
        if (target is null)
            return;

        int request = ++_animationRequest;
        if (AnimationCombo.SelectedItem is not ComboBoxItem { Tag: RenderObject.AnimationEntry entry })
        {
            target.SetAnimation(null);
            AnimationStatusText.Text = "";
            return;
        }

        var frames = await Task.Run(() =>
        {
            SkinningFrames? built = target.BuildAnimation(entry.Animation, entry.Row);
            return built;
        });

        if (request != _animationRequest)
            return;

        if (frames is null)
            return;

        target.SetAnimation(frames);
        AnimationStatusText.Text = $"{frames.FrameCount} frames, {frames.Duration:0.00} s";
    }

    private async void LoadSelectedLayer()
    {
        RenderObject? target = _animationObject;
        if (target is null)
            return;

        int request = ++_layerRequest;
        if (AnimationLayerCombo.SelectedItem is not ComboBoxItem { Tag: RenderObject.AnimationEntry entry })
        {
            target.SetLayer(null);
            return;
        }

        var frames = await Task.Run(() =>
        {
            SkinningFrames? built = target.BuildAnimation(entry.Animation, entry.Row);
            return built;
        });

        if (request != _layerRequest)
            return;

        if (frames is null)
            return;

        target.SetLayer(frames);
    }

    private void AnimationPlayNext(object sender, RoutedEventArgs e) => StepAnimation(previous: false);

    private void AnimationPlayPrevious(object sender, RoutedEventArgs e) => StepAnimation(previous: true);

    private void StepAnimation(bool previous)
    {
        if (_updatingAnimationUI || _animationObject is null)
            return;

        int index = _animationObject.PlayNextAnimation(Renderer, previous, AnimationCombo.SelectedIndex - 1);
        if (index < 0)
            return;

        _updatingAnimationUI = true;
        try
        {
            AnimationCombo.SelectedIndex = index + 1;
        }
        finally
        {
            _updatingAnimationUI = false;
        }

        _animationRequest++;
        _animationObject.IsPlaying = true;
    }

    private void ResetAnimation_Click(object sender, RoutedEventArgs e)
    {
        if (_animationObject is null)
            return;

        AnimationCombo.SelectedIndex = 0;
        AnimationLayerCombo.SelectedIndex = 0;

        _animationObject.IsPlaying = false;
    }

    private void AnimationPlayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingAnimationUI || _animationObject is null)
            return;

        if (_animationObject.AnimationTime >= _animationObject.AnimationDuration)
            _animationObject.AnimationTime = 0;

        _animationObject.IsPlaying = AnimationPlayToggle.IsChecked == true;
    }

    private void AnimationLoopToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingAnimationUI || _animationObject is null)
            return;

        _animationObject.LoopAnimation = AnimationLoopToggle.IsChecked == true;
        _animationObject.MarkPoseDirty();
    }

    private void AnimationAutoPlayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_updatingAnimationUI || _animationObject is null)
            return;

        _animationObject.AutoPlay = AnimationAutoPlayToggle.IsChecked == true;
    }

    private void AnimationRigToggle_Changed(object sender, RoutedEventArgs e)
    {
        ShowFirstPerson = AnimationRigToggle.IsChecked == true;
        FOV = 54;
    }

    private void AnimationHandIkToggle_Changed(object sender, RoutedEventArgs e)
    {
        HandConstraints = AnimationHandIkToggle.IsChecked == true;
        _animationObject?.MarkPoseDirty();
    }

    private void AnimationWeaponLayersToggle_Changed(object sender, RoutedEventArgs e)
    {
        UseWeaponLayers = AnimationWeaponLayersToggle.IsChecked == true;
        _animationObject?.MarkPoseDirty();
    }

    private void AnimationTimeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingAnimationUI || _animationObject is null)
            return;

        _animationObject.IsPlaying = false;
        _animationObject.AnimationTime = e.NewValue;
    }

    private void UpdateAnimationSpeed(Vector4 v)
    {
        if (_animationObject is not null)
            _animationObject.AnimationSpeed = v.X;
    }

    private void AnimationLayerWeightSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (AnimationLayerWeightText is null)
            return;

        AnimationLayerWeightText.Text = $"{e.NewValue:0.00}";
        if (_animationObject is not null)
        {
            _animationObject.LayerWeight = (float)e.NewValue;
            _animationObject.MarkPoseDirty();
        }
    }
}
