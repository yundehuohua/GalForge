using System.Collections;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Media;
using GalForge.App.Presentation;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Studio;
using GalForge.Core.Vfs;

namespace GalForge.App.Converters;

public static class GfConverters
{
    public static readonly IValueConverter FileSize = new FuncValueConverter<long?, string>(UiFormat.Size);
    public static readonly IValueConverter NodeIcon = new FuncValueConverter<VfsNode?, Geometry?>(n => Icon(UiFormat.IconKey(n)));
    public static readonly IValueConverter NodeKindLabel = new FuncValueConverter<VfsNode?, string>(UiFormat.KindLabel);
    public static readonly IValueConverter EngineStatusLabel = new FuncValueConverter<EngineSupportStatus, string>(UiFormat.StatusLabel);
    public static readonly IValueConverter SeverityLabel = new FuncValueConverter<DiagnosticSeverity, string>(UiFormat.SeverityLabel);
    public static readonly IValueConverter BlendModeLabel = new FuncValueConverter<SpriteBlendMode, string>(m => m switch
    {
        SpriteBlendMode.Multiply => "正片叠底",
        SpriteBlendMode.Screen => "滤色",
        SpriteBlendMode.Add => "相加",
        SpriteBlendMode.Overlay => "叠加",
        SpriteBlendMode.Darken => "变暗",
        SpriteBlendMode.Lighten => "变亮",
        _ => "正常"
    });
    public static readonly IValueConverter SeverityIcon = new FuncValueConverter<DiagnosticSeverity, Geometry?>(s =>
        Icon(s switch { DiagnosticSeverity.Error => "Icon.Error", DiagnosticSeverity.Warning => "Icon.Warning", _ => "Icon.Info" }));
    public static readonly IValueConverter OpacityPercent = new OpacityPercentConverter();
    public static readonly IValueConverter Percent = new PercentConverter();
    public static readonly IValueConverter ZoomToTransform = new FuncValueConverter<double, ITransform>(z => new ScaleTransform(z, z));
    public static readonly IValueConverter HasItems = new FuncValueConverter<object?, bool>(v =>
        v is ICollection c ? c.Count > 0 : v is IEnumerable e && e.Cast<object?>().Any());
    public static readonly IValueConverter IsNotNullOrEmpty = new FuncValueConverter<string?, bool>(s => !string.IsNullOrEmpty(s));
    public static readonly IValueConverter IsTrue = new FuncValueConverter<bool?, bool>(b => b == true);
    public static readonly IValueConverter IsFalse = new FuncValueConverter<bool?, bool>(b => b == false);
    public static readonly IValueConverter PlayPauseIcon = new FuncValueConverter<bool, Geometry?>(playing =>
        Icon(playing ? "Icon.Pause" : "Icon.Play"));
    public static readonly IValueConverter RailToggleIcon = new FuncValueConverter<bool, Geometry?>(expanded =>
        Icon(expanded ? "Icon.ChevronLeft" : "Icon.Menu"));
    public static readonly IValueConverter ThemeIcon = new FuncValueConverter<bool, Geometry?>(dark => Icon(dark ? "Icon.Moon" : "Icon.Sun"));
    public static readonly IValueConverter IsPositive = new FuncValueConverter<int, bool>(v => v > 0);
    public static readonly IValueConverter IntEquals = new IntEqualsConverter();
    public static readonly IValueConverter IntToDecimal = new IntToDecimalConverter();
    public static readonly IValueConverter EnumEquals = new EqualsConverter();
    public static readonly IValueConverter FlagSet = new FlagSetConverter();
    public static readonly IValueConverter FlagNotSet = new FlagNotSetConverter();

    internal static Geometry? Icon(string key) =>
        global::Avalonia.Application.Current is { } app && app.TryFindResource(key, out var v) ? v as Geometry : null;

    private sealed class EqualsConverter : IValueConverter
    {
        public object Convert(object? value, Type t, object? p, CultureInfo c) => value is not null && value.Equals(p);
        public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
    }

    private sealed class IntEqualsConverter : IValueConverter
    {
        public object Convert(object? value, Type t, object? p, CultureInfo c)
        {
            if (value is not int i) return false;
            return p switch
            {
                int pi => i == pi,
                string ps when int.TryParse(ps, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => i == parsed,
                _ => false
            };
        }

        public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => BindingOperations.DoNothing;
    }

    private sealed class IntToDecimalConverter : IValueConverter
    {
        public object? Convert(object? value, Type t, object? p, CultureInfo c) => value switch
        {
            int i => (decimal)i,
            decimal d => d,
            _ => 0m
        };

        public object? ConvertBack(object? value, Type t, object? p, CultureInfo c)
        {
            if (value is not decimal d) return BindingOperations.DoNothing;
            if (d < int.MinValue || d > int.MaxValue) return BindingOperations.DoNothing;
            return (int)Math.Round(d, MidpointRounding.AwayFromZero);
        }
    }

    private sealed class OpacityPercentConverter : IValueConverter
    {
        public object Convert(object? value, Type t, object? p, CultureInfo c) => value switch
        {
            float f when float.IsFinite(f) => Math.Round((decimal)Math.Clamp(f, 0f, 1f) * 100m, 1),
            double d when double.IsFinite(d) => Math.Round((decimal)Math.Clamp(d, 0d, 1d) * 100m, 1),
            _ => BindingOperations.DoNothing
        };

        public object ConvertBack(object? value, Type t, object? p, CultureInfo c)
        {
            if (value is not decimal percent) return BindingOperations.DoNothing;
            decimal normalized = Math.Clamp(percent, 0m, 100m) / 100m;
            return t == typeof(float) || t == typeof(float?)
                ? (object)(float)normalized
                : (object)(double)normalized;
        }
    }

    private sealed class PercentConverter : IValueConverter
    {
        public object Convert(object? value, Type t, object? p, CultureInfo c) => value switch
        {
            double d => $"{d * 100:0}%",
            float f => $"{f * 100:0}%",
            decimal m => $"{m * 100m:0}%",
            _ => "0%"
        };
        public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => BindingOperations.DoNothing;
    }

    private sealed class FlagSetConverter : IValueConverter
    {
        public object Convert(object? value, Type t, object? p, CultureInfo c) =>
            value is Enum v && p is Enum f && v.GetType() == f.GetType() && v.HasFlag(f);
        public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
    }

    private sealed class FlagNotSetConverter : IValueConverter
    {
        public object Convert(object? value, Type t, object? p, CultureInfo c) =>
            !(value is Enum v && p is Enum f && v.GetType() == f.GetType() && v.HasFlag(f));
        public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
    }
}
