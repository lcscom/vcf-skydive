using System.Text.RegularExpressions;

namespace Skydive.Policy;

/// <summary>Short spoken or typed commands that need no model (freefall, opensky "local commands"): browser
/// navigation and scrolling run at once, through the same policy, audit and screenshots as the agent's actions.
/// Anything longer than a known phrase goes to the agent as usual.</summary>
public static class QuickCommands
{
    public sealed record Quick(string Name, AgentAction Action);

    private static readonly (string[] Phrases, string Name, Func<AgentAction> Make)[] Table =
    {
        (new[] { "뒤로", "뒤로가기", "뒤로가", "이전페이지", "back", "goback" }, "뒤로", () => AgentAction.Key("alt+left")),
        (new[] { "앞으로", "앞으로가기", "다음페이지", "forward" }, "앞으로", () => AgentAction.Key("alt+right")),
        (new[] { "새로고침", "새로고침해", "refresh", "reload", "f5" }, "새로고침", () => AgentAction.Key("f5")),
        (new[] { "아래로", "아래로스크롤", "스크롤다운", "내려", "내려봐", "scrolldown", "pagedown", "down" }, "아래로 스크롤", () => new AgentAction("scroll") { Dy = 5 }),
        (new[] { "위로", "위로스크롤", "스크롤업", "올려", "올려봐", "scrollup", "pageup", "up" }, "위로 스크롤", () => new AgentAction("scroll") { Dy = -5 }),
        (new[] { "맨위로", "맨위", "처음으로", "top" }, "맨 위로", () => AgentAction.Key("home")),
        (new[] { "맨아래로", "맨아래", "끝으로", "bottom" }, "맨 아래로", () => AgentAction.Key("end")),
        (new[] { "다음탭", "nexttab" }, "다음 탭", () => AgentAction.Key("ctrl+tab")),
        (new[] { "이전탭", "prevtab", "previoustab" }, "이전 탭", () => AgentAction.Key("ctrl+shift+tab")),
    };

    private static readonly string[] Again = { "더", "조금더", "좀더", "한번더", "계속", "again", "more" };
    private static readonly Regex Polite = new(@"(해\s*주세요|해\s*줘|해\s*봐|주세요|줘|해라|하기|해|요)$", RegexOptions.Compiled);

    public static string Normalize(string text)
    {
        var t = text.Trim().ToLowerInvariant().TrimEnd('.', '!', '?', '~', '。');
        for (int i = 0; i < 2; i++) t = Polite.Replace(t, "").Trim();
        return Regex.Replace(t, @"[\s\-_]", "");
    }

    /// <summary>The quick command for <paramref name="text"/>, or null when it is a task for the agent.
    /// <paramref name="last"/> repeats the previous quick command for "더"/"again".</summary>
    public static Quick? Parse(string text, Quick? last = null)
    {
        if (text.Length > 24) return null;
        var n = Normalize(text);
        if (n.Length == 0) return null;
        if (Again.Contains(n)) return last;
        foreach (var (phrases, name, make) in Table)
            if (phrases.Contains(n)) return new Quick(name, make());
        return null;
    }
}
