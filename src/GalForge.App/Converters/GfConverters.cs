using System.Collections;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;
using GalForge.App.Presentation;
using GalForge.Core.Catalog;
using GalForge.Core.Operations;
using GalForge.Core.Vfs;

namespace GalForge.App.Converters;

public static class GfConverters
{
    public static readonly IValueConverter FileSize = new FuncValueConverter<long?, string>(UiFormat.Size);
    public static readonly IValueConverter NodeIcon = new FuncValueConverter<VfsNode?, Geometry?>(n => Icon(UiFormat.IconKey(n)));
    public static readonly IValueConverter NodeKindLabel = new FuncValueConverter<VfsNode?, string>(UiFormat.KindLabel);
    public static readonly IValueConverter EngineStatusLabel = new FuncValueConverter<EngineSupportStatus, string>(UiFormat.StatusLabel);
    public static readonly IValueConverter SeverityLabel = new FuncValueConverter<DiagnosticSeverity, string>(UiFormat.SeverityLabel);
    public static readonly IValueConverter SeverityIcon = new FuncValueConverter<DiagnosticSeverity, Geometry?>(s =>
        Icon(s switch { DiagnosticSeverity.Error => "Icon.Error", DiagnosticSeverity.Warning => "Icon.Warning", _ => "Icon.Info" }));
    public static readonly IValueConverter Percent = new FuncValueConverter<double, string>(v => $"{v * 100:0}%");
    public static readonly IValueConverter ZoomToTransform = new FuncValueConverter<double, ITransform>(z => new ScaleTransform(z, z));
    public static readonly IValueConverter ThemeIcon = new FuncValueConverter<bool, Geometry?>(dark => Icon(dark ? "Icon.Moon" : "Icon.Sun"));
    public static readonly IValueConverter IsNotNullOrEmpty = new FuncValueConverter<string?, bool>(s => !string.IsNullOrEmpty(s));
    public static readonly IValueConverter HasItems = new FuncValueConverter<object?, bool>(v =>
        v is ICollection c ? c.Count > 0 : v is IEnumerable e && e.GetEnumerator().MoveNext());
    public static readonly IValueConverter EnumEquals = new EqualsConverter();
    public static readonly IValueConverter FlagSet = new FlagSetConverter();

    internal static Geometry? Icon(string key) =>
        global::Avalonia.Application.Current is { } app && app.TryFindResource(key, out var v) ? v as Geometry : null;

    private sealed class EqualsConverter : IValueConverter
    {
        public object Convert(object? value, Type t, object? p, CultureInfo c) => value is not null && value.Equals(p);
        public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
    }

    private sealed class FlagSetConverter : IValueConverter
    {
        public object Convert(object? value, Type t, object? p, CultureInfo c) =>
            value is Enum v && p is Enum f && v.GetType() == f.GetType() && v.HasFlag(f);
        public object ConvertBack(object? value, Type t, object? p, CultureInfo c) => throw new NotSupportedException();
    }
}
