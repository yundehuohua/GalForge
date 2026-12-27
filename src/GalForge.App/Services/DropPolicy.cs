namespace GalForge.App.Services;

public enum DropActionKind { None, OpenRoot, ImportStudioImages, Rejected }

public sealed record DropDecision(DropActionKind Kind, IReadOnlyList<string> Paths, string OverlayTitle, string OverlaySubtitle);

public static class DropPolicy
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif", ".tif", ".tiff"
    };

    public static DropDecision Evaluate(IReadOnlyList<string> localPaths, int activeTabIndex, bool isBusy,
        bool? allStorageItemsAreFiles = null)
    {
        if (isBusy) return new(DropActionKind.Rejected, [], "当前任务正在进行中", "请等待或取消当前任务后再拖放");
        if (localPaths.Count == 0) return new(DropActionKind.None, [], "", "");
        bool studio = activeTabIndex == 1;
        bool images = localPaths.All(p => ImageExtensions.Contains(Path.GetExtension(p))) &&
            (allStorageItemsAreFiles ?? localPaths.All(File.Exists));
        if (studio && images)
            return new(DropActionKind.ImportStudioImages, [.. localPaths], "松开以追加到立绘合成", $"将追加 {localPaths.Count} 张图片到当前画布");
        if (localPaths.Count == 1 && (allStorageItemsAreFiles.HasValue || Directory.Exists(localPaths[0]) || File.Exists(localPaths[0])))
            return new(DropActionKind.OpenRoot, [localPaths[0]], "松开以打开",
                studio ? "将切换到资源解包并打开此项目" : "支持游戏目录、资源封包、图像或元数据");
        return images
            ? new(DropActionKind.Rejected, [], "多张图片请拖放到「立绘合成」页面", "切换至立绘合成后可一次导入多张图层")
            : new(DropActionKind.Rejected, [], "不支持同时拖入多个目录或混合项目", "请一次拖入单个游戏目录或资源封包");
    }
}
