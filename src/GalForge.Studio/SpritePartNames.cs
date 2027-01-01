namespace GalForge.Studio;

internal static class SpritePartNames
{
    private static readonly char[] Separators = ['_', '-', ' ', '.', '/', '　'];

    internal static string? PosePrefix(string name)
    {
        var tokens = name.ToLowerInvariant().Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < tokens.Length; i++)
            if (ClassifyToken(tokens[i]) == "姿势")
                return string.Join('_', tokens, 0, i + 1);
        return null;
    }

    internal static string? Classify(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        string[] tokens = name.ToLowerInvariant().Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        for (int i = tokens.Length - 1; i >= 0; i--)
            if (ClassifyToken(tokens[i]) is { } role) return role;
        return null;
    }

    private static string? ClassifyToken(string value)
    {
        var token = value.AsSpan().TrimEnd("0123456789").ToString();
        return Role(token) ?? (token.Length > 1 && token[^1] is >= 'a' and <= 'z' ? Role(token[..^1]) : null);
    }

    private static string? Role(string token) => token switch
    {
        "body" or "base" or "fullbody" or "全身" or "全身立绘" or "底图" or "底圖" or "胴体" or "ボディ" or "ボディー" or "素体" or "体" or "身体" or "本体" or "ベース" => "身体",
        "pose" or "stand" or "ポーズ" or "立ち絵" or "姿势" or "姿勢" => "姿势",
        "服" or "衣服" or "衣装" or "服装" or "制服" or "clothes" or "cloth" or "clothing" or "dress" or "costume" or "outfit" => "服装",
        "face" or "expr" or "expression" or "顔" or "かお" or "フェイス" or "脸" or "臉" or "表情" or "笑顔" or "笑い" or "泣き" or "smile" or "happy" or "sad" or "angry" => "表情",
        "eye" or "eyes" or "目" or "眼" or "眼睛" or "瞳" => "眼睛",
        "mouth" or "lip" or "口" or "嘴" or "嘴型" or "口型" => "嘴型",
        "brow" or "brows" or "eyebrow" or "eyebrows" or "眉" or "眉毛" => "眉毛",
        "hair" or "髪" or "髪型" or "发型" or "髮型" => "发型",
        "acc" or "accessory" or "accessories" or "アクセ" or "小物" or "配饰" => "配饰",
        "blush" or "頬" or "頬染め" or "赤面" or "照れ" or "脸红" => "脸红",
        "眼鏡" or "眼镜" or "メガネ" or "glasses" => "眼镜",
        "hat" or "帽子" => "帽子",
        _ => null
    };
}
