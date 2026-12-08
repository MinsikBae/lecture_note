using Markdig;

namespace LectureNotes.Core.Reports;

public static class ReportMarkdownRenderer
{
    internal static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UsePipeTables().DisableHtml().Build();

    public static string Render(MeetingReportDraft draft)
    {
        var sections = new List<string>();
        Add(sections, "#", draft.Topic);
        Add(sections, "##", "핵심 요약", draft.Summary);
        Add(sections, "##", "회사소개", draft.CompanyIntroductions);
        Add(sections, "##", "토론내용", draft.Discussion);
        Add(sections, "##", "Q&A", draft.Qa);
        var wrapUp = new List<string>();
        Add(wrapUp, "###", "정리", draft.WrapUp);
        Add(wrapUp, "###", "후속 조치", string.Join("\n", draft.FollowUps.Where(x => !string.IsNullOrWhiteSpace(x.Task))
            .Select(x => "- " + string.Join(" · ", new[] { x.Task, x.Owner, x.DueDate }.Where(y => !string.IsNullOrWhiteSpace(y))))));
        Add(sections, "##", "Wrap-up 및 추후 팔로업", string.Join("\n\n", wrapUp));
        if (draft.PastedMinutes.Length > 0)
            Add(sections, "##", "상세 진행 내용", draft.PastedMinutes);
        return string.Join("\n\n", sections);
    }

    public static string Render(SeminarReportDraft draft)
    {
        var sections = new List<string>();
        Add(sections, "#", draft.TrainingName);
        Add(sections, "##", "개요", draft.Overview);
        Add(sections, "##", "세션별 주요 내용", draft.Sessions);
        Add(sections, "##", "Q&A", draft.Qa);
        Add(sections, "##", "종합 요약 및 업무 연관성", draft.Summary);
        return string.Join("\n\n", sections);
    }

    public static string MeetingAttendees(MeetingReportDraft? draft)
    {
        if (draft?.ParticipantMetadata is not { IsExplicit: true } participants)
            return draft?.Attendees ?? "";
        return string.Join("\n", participants.Counterparties.Prepend(participants.Own)
            .Where(group => !string.IsNullOrWhiteSpace(group.Attendees) || !string.IsNullOrWhiteSpace(group.Company))
            .Select(group => string.Join(" · ", new[] { group.Company, group.Attendees }
                .Where(value => !string.IsNullOrWhiteSpace(value)))));
    }

    public static string ToHtml(string markdown) => Markdown.ToHtml(markdown, Pipeline);

    private static void Add(List<string> sections, string marker, string heading, string? body = null)
    {
        if (string.IsNullOrWhiteSpace(heading) || (body is not null && string.IsNullOrWhiteSpace(body)))
            return;
        sections.Add(body is null ? $"{marker} {heading}" : $"{marker} {heading}\n\n{body}");
    }
}
