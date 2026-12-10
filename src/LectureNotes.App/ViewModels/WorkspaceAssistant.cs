using LectureNotes.Core;
using LectureNotes.Core.Services;
using LectureNotes.Core.Reports;

namespace LectureNotes.App.ViewModels;

public sealed partial class WorkspaceViewModel
{
    public bool HasRecord => _lecture is not null;
    public bool CanUseAssistant => CanUseSavedRecord;

    public Task AskAssistantAsync(string message, IReadOnlyList<AssistantTurn> history,
        Action<string> showReply, Action<string> confirmAction)
    {
        if (!CanUseAssistant) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var client = Client();
            await SaveAsync();
            var lecture = Snapshot();
            Status = "AI 답변을 준비 중입니다.";
            var reply = await client.AskAssistantAsync(lecture, message, history, token);
            showReply(reply.Markdown);

            foreach (var action in reply.Actions)
            {
                token.ThrowIfCancellationRequested();
                if (_lecture?.Id != lecture.Id) return;
                var confirmation = await ApplyAssistantActionAsync(action, client, token);
                await SaveAsync();
                confirmAction(confirmation);
            }

            Status = "AI 답변을 표시했습니다.";
        });
    }

    private async Task<string> ApplyAssistantActionAsync(AssistantAction action, OpenAIClient client,
        CancellationToken token)
    {
        switch (action)
        {
            case AddAliasAction alias:
                await AddAliasAsync(alias.Before, alias.After);
                ApplyRecordReplacements(text => text.Replace(alias.Before.Trim(), alias.After.Trim(), StringComparison.OrdinalIgnoreCase));
                return $"치환 등록 · {alias.Before} → {alias.After}";
            case ApplyReplacementsAction:
                ApplyRecordReplacements(Aliases.ApplyReplacements);
                return "현재 기록에 치환 적용";
            case UpdateTitleAction title:
                Title = title.Title.Trim();
                return "기록 제목 변경";
            case UpdateReportAction update:
                var current = AddRevision(Snapshot(), "AI 보고서 수정 전");
                var report = (current.FinalReport ?? new FinalReport { Style = FinalReportStyle(ReportType, DetailedSummary) }) with
                {
                    Markdown = Aliases.ApplyReplacements(update.Markdown),
                    GeneratedBy = AppSettings.ProductionModel,
                    BodyTemplateId = null, BaseMarkdown = null, BodyVariants = null
                };
                SetReport(SyncAssistantDrafts(current with { FinalReport = report }));
                return "보고서 수정";
            case ChangeReportStyleAction change:
                var previous = AddRevision(Snapshot(), "AI 양식 변경 전");
                var changed = previous.FinalReport ?? new FinalReport();
                if (change.Regenerate)
                {
                    RequireSource();
                    changed = await client.GenerateFinalAsync(previous, change.Style, CaptureSettings(),
                        detailedMeeting: !IsSeminar(change.Style) && DetailedSummary,
                        ownCompany: Prefer(previous.MeetingReportDraft?.ParticipantMetadata?.Own.Company, _settings.Core.DefaultCompany),
                        counterparty: previous.FinalReport?.CounterpartyName ?? previous.PendingCounterpartyName,
                        cancellationToken: token,
                        reportLanguage: previous.FinalReport?.Language ?? ReportLanguage);
                }
                else
                {
                    changed = changed with
                    {
                        Style = change.Style, BodyTemplateId = null, BaseMarkdown = null, BodyVariants = null
                    };
                }
                SetReport(SyncAssistantDrafts(previous with { FinalReport = changed }));
                var style = SessionRow.ReportStyleLabel(change.Style);
                return change.Regenerate ? $"{style} 보고서 재생성" : $"보고서 양식 변경 · {style}";
            default:
                throw new InvalidOperationException("지원하지 않는 AI 작업입니다.");
        }
    }

    private static SavedLecture SyncAssistantDrafts(SavedLecture lecture)
    {
        if (lecture.FinalReport is not { } report || IsSeminar(report.Style)) return ParseDrafts(lecture);
        var updated = ReportDraftParser.ParseMeeting(report.Markdown);
        var existing = lecture.MeetingReportDraft?.FollowUps ?? [];
        var followUps = updated.FollowUps.Select(task => existing.FirstOrDefault(item => item.Task == task.Task) ?? task).ToArray();
        return ParseDrafts(lecture with
        {
            MeetingReportDraft = (lecture.MeetingReportDraft ?? new()) with { FollowUps = followUps }
        });
    }

    private void ApplyRecordReplacements(Func<string, string> replace)
    {
        var lecture = Snapshot();
        if (lecture.FinalReport is { } report)
        {
            var updated = report with
            {
                Markdown = replace(report.Markdown),
                BaseMarkdown = report.BaseMarkdown is { } text ? replace(text) : null,
                BodyVariants = report.BodyVariants?.Select(variant => variant with { Markdown = replace(variant.Markdown) }).ToArray()
            };
            var revised = AddRevision(lecture, "치환 적용 전");
            var draft = revised.MeetingReportDraft;
            if (draft is not null)
                draft = draft with
                {
                    FollowUps = draft.FollowUps.Select(task => task with
                    {
                        Task = replace(task.Task), Owner = replace(task.Owner), DueDate = replace(task.DueDate)
                    }).ToArray()
                };
            SetReport(ParseDrafts(revised with { FinalReport = updated, MeetingReportDraft = draft }));
        }

        SourceText = replace(SourceText);
        TranslatedText = replace(TranslatedText);
        _lecture = _lecture! with
        {
            SourceTranscript = replace(lecture.SourceTranscript),
            FinalTranscript = replace(lecture.FinalTranscript),
            PastedMinutes = lecture.PastedMinutes is { } pasted ? replace(pasted) : null
        };
        MarkDirty();
    }
}
