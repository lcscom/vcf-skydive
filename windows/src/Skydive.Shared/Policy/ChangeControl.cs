using System.Text.RegularExpressions;

namespace Skydive.Policy;

/// <summary>Change-management rules of the console (FSI change control): a change request number for the
/// session, and change plans that are written read-only, approved, then executed as approved.</summary>
public static class ChangeControl
{
    /// <summary>Normalises and checks a ticket number; returns (ticket, null) or (null, error).</summary>
    public static (string? Ticket, string? Error) CheckTicket(string? input, ConsoleConfig.ChangeTicketSection cfg)
    {
        var t = (input ?? "").Trim().ToUpperInvariant();
        if (t.Length == 0) return (null, $"{cfg.Label}를 입력하세요");
        if (t.Length > 40) return (null, $"{cfg.Label}가 너무 깁니다");
        bool ok;
        try { ok = Regex.IsMatch(t, cfg.Pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
        catch (RegexMatchTimeoutException) { ok = false; }
        return ok ? (t, null) : (null, $"{cfg.Label} 형식이 아닙니다 ({cfg.Pattern})");
    }

    /// <summary>What the agent is told when asked for a plan. The host also forces read-only for this run.</summary>
    public static string PlanRequest(string goal) =>
        "[계획 모드: 화면을 조회만 하고 어떤 것도 입력·저장·변경하지 마세요. 필요한 화면을 열어 현재 상태를 확인한 뒤, " +
        "아래 작업을 수행할 변경 계획을 done의 summary에 작성하세요. 형식: 첫 줄 '현재 상태: …', 이어서 번호 목록으로 단계마다 " +
        "'대상 콘솔 > 메뉴 경로 · 할 일 · 입력값', 그다음 '검증: …'(변경 후 무엇을 확인할지), '되돌리기: …'(원복 방법), " +
        "'영향: …'(영향받는 대상). 계획만 쓰고 실행하지 마세요.] " + goal;

    /// <summary>What the agent is told when an approved plan runs.</summary>
    public static string ExecuteApproved(Plan p, string? ticket) =>
        $"[승인된 변경 계획 {p.Id}{(ticket != null ? $" ({ticket})" : "")}을 그대로 실행하세요. 계획에 없는 변경은 하지 말고, " +
        "화면이 계획과 다르면 멈추고 무엇이 다른지 말하세요. 끝나면 계획의 '검증'을 수행해 결과를 summary에 '검증: …'으로 적으세요.]\n" +
        $"목표: {p.Goal}\n승인된 계획:\n{p.Text}";

    public sealed record Plan(string Id, string Goal, string Text, string Sha256, DateTimeOffset At)
    {
        public int Steps => Text.Split('\n').Count(l => Regex.IsMatch(l.TrimStart(), @"^\d+[.)]\s"));
    }

    public static Plan MakePlan(long n, string goal, string text, DateTimeOffset at)
    {
        text = text.Trim();
        return new Plan($"P{at:MMdd}-{n:000}", goal, text, AuditLog.Sha256Hex(goal + "\n" + text), at);
    }

    /// <summary>Whether a finished plan run produced something approvable: it ended well and has numbered steps.</summary>
    public static string? PlanProblem(bool ok, string text)
    {
        if (!ok) return "계획 작성이 완료되지 않았습니다";
        if (string.IsNullOrWhiteSpace(text)) return "계획이 비어 있습니다";
        return Regex.IsMatch(text, @"(^|\n)\s*\d+[.)]\s") ? null : "번호가 붙은 단계가 없습니다 (계획을 다시 요청하세요)";
    }
}
