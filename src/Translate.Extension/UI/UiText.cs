namespace Translate.Extension;

internal static class UiText
{
    internal static string Target(UiTarget target) => target == UiTarget.English ? "英文" : "简体中文";
    internal static string Direction(UiTarget target) => target == UiTarget.English ? "简体中文 → 英文" : "英文 → 简体中文";
}
