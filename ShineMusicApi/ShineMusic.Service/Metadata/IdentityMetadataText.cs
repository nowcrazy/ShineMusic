using System.Text;

namespace ShineMusic.Service;

/// <summary>身份元数据的保守文本等价规则：仅归一化 Unicode 宽度、大小写和空白。</summary>
public static class IdentityMetadataText
{
    /// <summary>保留标点和版本词，避免将 Clean、Explicit、Remaster 或 Deluxe 当作同一版本。</summary>
    public static bool AreEquivalent(string left, string right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) return false;
        try
        {
            return string.Equals(Normalize(left), Normalize(right), StringComparison.Ordinal);
        }
        catch (ArgumentException)
        {
            // 无效 Unicode 不能用来证明两个身份字段等价。
            return false;
        }
    }

    private static string Normalize(string value)
    {
        // 折叠空白而不删除词间边界；“Album 1”和“Album1”不能证明是同一专辑。
        var normalized = value.Normalize(NormalizationForm.FormKC).Trim();
        var result = new StringBuilder(normalized.Length);
        var pendingSpace = false;
        foreach (var character in normalized)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = result.Length > 0;
                continue;
            }
            if (pendingSpace) result.Append(' ');
            result.Append(character);
            pendingSpace = false;
        }
        return result.ToString().ToUpperInvariant();
    }
}
