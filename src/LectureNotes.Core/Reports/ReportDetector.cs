using System.Text.Json;

namespace LectureNotes.Core.Reports;

public sealed record ReportDetection(ReportStyle Style, string CounterpartyName, double Confidence,
    string Rationale, bool IsHeuristic = false);

public static class ReportDetector
{
    public static ReportDetection Parse(string output, string? evidence = null, string? ownCompany = null)
    {
        var json = output.Trim();
        if (json.StartsWith("```", StringComparison.Ordinal))
        {
            var first = json.IndexOf('\n');
            if (first >= 0 && json.EndsWith("```", StringComparison.Ordinal))
                json = json[(first + 1)..^3].Trim();
        }

        var payload = JsonSerializer.Deserialize<DetectionPayload>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new JsonException("Expected a detection object.");
        if (payload.CounterpartyName is null || payload.Confidence is null || payload.Rationale is null)
            throw new JsonException("Detection response is missing required fields.");
        var style = payload.Category switch
        {
            "meeting" => ReportStyle.Meeting,
            "partnering" => ReportStyle.Partnering,
            "seminar" => ReportStyle.SeminarBrief,
            _ => throw new JsonException("Unknown report category.")
        };

        var company = payload.CounterpartyName.Trim();
        var isPlaceholder = company.ToLowerInvariant() is "없음" or "미상" or "알 수 없음" or "unknown" or "n/a"
            or "상대사" or "외부 회사" or "당사" or "none";
        if (style != ReportStyle.Partnering || isPlaceholder
            || string.Equals(company, ownCompany?.Trim(), StringComparison.OrdinalIgnoreCase)
            || (evidence is not null && !evidence.Contains(company, StringComparison.OrdinalIgnoreCase)))
            company = "";
        return new ReportDetection(style, company, Math.Clamp(payload.Confidence.Value, 0, 1), payload.Rationale.Trim());
    }

    public static ReportDetection Heuristic(string source, string translation = "")
    {
        var text = source + "\n" + translation;
        var partnering = Score(text, ("파트너링", 7), ("partnering", 7), ("business matching", 5),
            ("poc", 4), ("proof of concept", 4), ("협업", 2), ("제휴", 3), ("라이선스", 3),
            ("도입 검토", 3), ("내부 검토", 2), ("내부 부서", 2), ("자료 공유", 2), ("자료를 보내", 2),
            ("플랫폼 소개", 2), ("서비스 소개", 2), ("사업개발", 3));
        var seminar = Score(text, ("세미나", 6), ("seminar", 6), ("강연", 4), ("lecture", 4), ("교육", 3),
            ("연사", 3), ("강사", 3), ("세션", 1), ("수강", 3), ("발표를 들", 2));
        var meeting = Score(text, ("회의", 3), ("meeting", 2), ("안건", 3), ("결정사항", 3),
            ("업무", 1), ("담당자", 2), ("진행 상황", 2), ("주간", 1));

        if (partnering >= 5 && partnering >= seminar)
            return new(ReportStyle.Partnering, "", Math.Min(0.88, 0.62 + partnering * 0.015),
                "외부 회사 간 제안·검토 또는 POC·후속 협업 신호가 확인되었습니다.", true);
        if (seminar >= 4 && seminar > meeting)
            return new(ReportStyle.SeminarBrief, "", Math.Min(0.86, 0.60 + seminar * 0.015),
                "강연·교육 중심의 일방향 설명 흐름이 확인되었습니다.", true);
        return new(ReportStyle.Meeting, "", meeting > 0 ? 0.64 : 0.52,
            "일반 논의·업무 회의 흐름에 가깝습니다.", true);
    }

    private static int Score(string text, params (string Text, int Weight)[] patterns) =>
        patterns.Where(pattern => text.Contains(pattern.Text, StringComparison.OrdinalIgnoreCase)).Sum(pattern => pattern.Weight);

    private sealed record DetectionPayload(string? Category, string? CounterpartyName, double? Confidence, string? Rationale);
}
