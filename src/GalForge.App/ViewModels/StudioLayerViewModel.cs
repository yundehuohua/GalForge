using CommunityToolkit.Mvvm.ComponentModel;
using GalForge.Core.Studio;

namespace GalForge.App.ViewModels;

public sealed partial class StudioLayerViewModel : ObservableObject
{
    public string LayerId { get; }
    public string DisplayName { get; }
    public string SourceRef { get; }
    public string? GroupId { get; }
    public bool MutuallyExclusive { get; }
    public int? SubImageIndex { get; }
    public SpriteSourceRect? SourceRect { get; }

    [ObservableProperty] private bool _visible;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OffsetText))] private int _offsetX;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OffsetText))] private int _offsetY;
    [ObservableProperty] private int _zIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OpacityText), nameof(IsTranslucent))] private float _opacity;
    [ObservableProperty] private SpriteBlendMode _blendMode;

    public bool HasGroup => !string.IsNullOrEmpty(GroupId);
    public string OffsetText => $"{OffsetX:+0;-0;0}, {OffsetY:+0;-0;0}";
    public string OpacityText => $"{Opacity * 100:0}%";
    public bool IsTranslucent => Opacity < 0.999f;

    public StudioLayerViewModel(SpriteLayerDefinition def, bool mutuallyExclusive = false)
    {
        LayerId = def.LayerId;
        DisplayName = def.DisplayName;
        SourceRef = def.SourceRef;
        GroupId = def.GroupId;
        MutuallyExclusive = mutuallyExclusive;
        SubImageIndex = def.SubImageIndex;
        SourceRect = def.SourceRect;
        _visible = def.Visible;
        _offsetX = def.OffsetX;
        _offsetY = def.OffsetY;
        _zIndex = def.ZIndex;
        _opacity = def.Opacity;
        _blendMode = def.BlendMode;
    }

    public SpriteLayerDefinition ToDefinition() => new(
        LayerId,
        DisplayName,
        SourceRef,
        OffsetX,
        OffsetY,
        ZIndex,
        Visible,
        Opacity,
        BlendMode,
        GroupId,
        SourceRect,
        SubImageIndex);
}
