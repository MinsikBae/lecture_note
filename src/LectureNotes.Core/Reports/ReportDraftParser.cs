using System.Text.RegularExpressions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace LectureNotes.Core.Reports;

public static class ReportDraftParser
{
    public static MeetingReportDraft ParseMeeting(string markdown, MeetingReportDraft? existing = null)
    {
        var parsed = Parse(markdown);
        var draft = existing ?? new MeetingReportDraft();
        var summaries = new List<string>();
        var introductions = new List<string>();
        var discussion = new List<string>();
        var qa = new List<string>();
        var wrapUp = new List<string>();
        var tasks = new List<MeetingFollowUp>();
        foreach (var (heading, body) in parsed.Sections)
        {
            var normalized = Normalize(heading);
            if (normalized is "핵심요약" or "요약" or "executivesummary" or "summary" or "meetingsummary" or "partneringsummary")
                summaries.Add(body);
            else if (normalized is "회사소개" or "기업소개" or "companyoverview" or "companyintroduction" or "companyintroductions")
                introductions.Add(body);
            else if (normalized is "qa" or "질의응답")
                qa.Add(body);
            else if (normalized is "wrapup및추후팔로업" or "wrapupfollowup" or "wrapupandfollowup" or "wrapup" or "마무리")
                ParseWrapUp(body, wrapUp, tasks);
            else if (normalized is "후속조치" or "할일목록" or "실행과제" or "액션아이템" or "actionitems" or "followup" or "followups" or "nextsteps")
                AddTasks(body, tasks);
            else if (normalized is "정리" or "결론" or "conclusion" or "wrapupsummary")
                wrapUp.Add(body);
            else
                discussion.Add(normalized is "토론내용" or "회의내용" or "discussion" or "keytopics" or "" ? body : $"### {heading}\n\n{body}");
        }

        return draft with
        {
            Topic = string.IsNullOrWhiteSpace(draft.Topic) ? parsed.Title : draft.Topic,
            Summary = Join(summaries),
            CompanyIntroductions = Join(introductions),
            Discussion = Join(discussion),
            Qa = Join(qa),
            WrapUp = Join(wrapUp),
            FollowUps = draft.FollowUps.Count > 0 ? draft.FollowUps : tasks.Take(5).ToArray()
        };
    }

    public static SeminarReportDraft ParseSeminar(string markdown, SeminarReportDraft? existing = null)
    {
        var parsed = Parse(markdown);
        var draft = existing ?? new SeminarReportDraft();
        var overview = new List<string>();
        var sessions = new List<string>();
        var qa = new List<string>();
        var summary = new List<string>();
        foreach (var (heading, body) in parsed.Sections)
        {
            switch (Normalize(heading))
            {
                case "개요":
                case "overview":
                case "trainingoverview":
                    overview.Add(body); break;
                case "세션별주요내용":
                case "sessionhighlights":
                case "sessions":
                case "keytopics":
                case "":
                    sessions.Add(body); break;
                case "qa":
                case "질의응답":
                    qa.Add(body); break;
                case "종합요약및업무연관성":
                case "종합요약":
                case "요약":
                case "keytakeawaysandrelevance":
                case "keytakeaways":
                case "summary":
                case "executivesummary":
                    summary.Add(body); break;
                default:
                    sessions.Add($"### {heading}\n\n{body}"); break;
            }
        }

        return draft with
        {
            TrainingName = string.IsNullOrWhiteSpace(draft.TrainingName) ? parsed.Title : draft.TrainingName,
            Overview = Join(overview), Sessions = Join(sessions), Qa = Join(qa), Summary = Join(summary)
        };
    }

    private static void ParseWrapUp(string markdown, List<string> wrapUp, List<MeetingFollowUp> tasks)
    {
        foreach (var (heading, body) in Parse(markdown, sectionLevel: 3).Sections)
        {
            if (Normalize(heading) is "후속조치" or "할일목록" or "실행과제" or "액션아이템" or "actionitems" or "followup" or "followups" or "nextsteps")
                AddTasks(body, tasks);
            else
                wrapUp.Add(body);
        }
    }

    private static void AddTasks(string markdown, List<MeetingFollowUp> tasks)
    {
        foreach (var line in markdown.Split('\n'))
        {
            var match = Regex.Match(line, @"^ {0,3}(?:[-*+]|\d+[.)])\s+(?:\[[ xX]\]\s*)?(.+)$");
            if (match.Success && !string.IsNullOrWhiteSpace(match.Groups[1].Value))
                tasks.Add(new MeetingFollowUp(Guid.NewGuid(), match.Groups[1].Value.Trim()));
        }
    }

    private static (string Title, List<(string Heading, string Body)> Sections) Parse(string markdown, int sectionLevel = 2)
    {
        markdown = markdown.ReplaceLineEndings("\n");
        var document = Markdown.Parse(markdown);
        var sections = new List<(string, string)>();
        string title = "", heading = "";
        var start = 0;
        foreach (var block in document.OfType<HeadingBlock>().Where(x => x.Level <= sectionLevel))
        {
            var text = string.Concat(block.Inline?.Descendants<LiteralInline>().Select(x => x.Content.ToString()) ?? []);
            var body = markdown[start..block.Span.Start].Trim();
            if (body.Length > 0)
                sections.Add((heading, body));
            if (sectionLevel == 2 && block.Level == 1 && title.Length == 0)
            {
                title = text;
                heading = "";
            }
            else
                heading = text;

            start = block.Span.End + 1;
        }

        var tail = markdown[start..].Trim();
        if (tail.Length > 0)
            sections.Add((heading, tail));
        return (title, sections);
    }

    private static string Normalize(string heading) => Regex.Replace(heading.ToLowerInvariant(), @"[^\p{L}\p{N}]", "");
    private static string Join(IEnumerable<string> sections) => string.Join("\n\n", sections);
}
