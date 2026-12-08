using System.Windows;
using System.Windows.Controls;
using LectureNotes.Core;

namespace LectureNotes.App.Views;

public partial class MainWindow
{
    private readonly Dictionary<string, TextBox> _fields = [];
    private MeetingReportDraft? _meeting;
    private SeminarReportDraft? _seminar;
    private ReportStyle _structuredStyle;
    private bool _structuredDirty;

    private void PopulateStructured()
    {
        StructuredFields.Children.Clear();
        _fields.Clear();
        _structuredDirty = false;
        if (_workspace.Lecture is null) return;
        var lecture = _workspace.ReportSnapshot();
        _structuredStyle = _workspace.ReportType ?? lecture.FinalReport?.Style ?? ReportStyle.Meeting;
        var draft = lecture.MeetingReportDraft ?? new MeetingReportDraft { Topic = lecture.Title };
        var seminar = lecture.SeminarReportDraft ?? new SeminarReportDraft { TrainingName = lecture.Title };
        if (_structuredStyle is ReportStyle.SeminarBrief or ReportStyle.SeminarFull)
        {
            _meeting = null;
            _seminar = seminar;
            AddField("작성자", seminar.Author);
            AddField("검토자", seminar.Reviewer);
            AddField("승인자", seminar.Approver);
            AddField("교육명", seminar.TrainingName);
            AddField("교육일", seminar.TrainingDate);
            AddField("교육 시간", seminar.TrainingTime);
            AddField("장소", seminar.Location);
            AddField("개요", seminar.Overview, true);
            AddField("세션별 정리", seminar.Sessions, true);
            AddField("Q&A", seminar.Qa, true);
            AddField("요약", seminar.Summary, true);
        }
        else
        {
            _seminar = null;
            _meeting = draft;
            AddField("주제", draft.Topic);
            AddField("일시", draft.DateTime);
            AddField("참석자", draft.Attendees);
            AddField("장소", draft.Location);
            AddField("요약", draft.Summary, true);
            AddField("회사소개", draft.CompanyIntroductions, true);
            AddField("논의사항", draft.Discussion, true);
            AddField("Q&A", draft.Qa, true);
            AddField("마무리", draft.WrapUp, true);
            AddField("후속조치 목록", string.Join("\n", draft.FollowUps.Select(x => $"{x.Task} | {x.Owner} | {x.DueDate}")), true,
                "한 줄에 하나씩 입력하세요. 작업 | 담당자 | 기한");
        }
    }

    private void AddField(string label, string value, bool multiline = false, string? hint = null)
    {
        var editor = new TextBox
        {
            Text = value, Margin = new Thickness(0, 2, 0, 10), MinHeight = multiline ? 80 : 34,
            AcceptsReturn = multiline, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
        };
        System.Windows.Automation.AutomationProperties.SetName(editor, label);
        StructuredFields.Children.Add(new TextBlock { Text = label, FontWeight = FontWeights.SemiBold });
        if (hint is not null) StructuredFields.Children.Add(new TextBlock { Text = hint, FontSize = 12 });
        StructuredFields.Children.Add(editor);
        _fields.Add(label, editor);
        editor.TextChanged += (_, _) =>
        {
            ApplyStructured(!_structuredDirty);
            _structuredDirty = true;
        };
    }

    private string Field(string label) => _fields[label].Text.Trim();

    private async void SaveStructured(object sender, RoutedEventArgs e) =>
        await _workspace.RunAsync(async _ =>
        {
            await _workspace.SaveAsync();
            _workspace.Status = "구조화 편집 내용을 저장했습니다.";
            _structuredDirty = false;
        });

    private void ApplyStructured(bool saveRevision)
    {
        var meeting = _meeting;
        var seminar = _seminar;
        if (meeting is not null)
        {
            var existingActions = meeting.FollowUps;
            var actions = Field("후속조치 목록").ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Split('|', 3, StringSplitOptions.TrimEntries))
                .Where(x => x[0].Length > 0)
                .Select(parts =>
                {
                    var owner = parts.ElementAtOrDefault(1) ?? "";
                    var due = parts.ElementAtOrDefault(2) ?? "";
                    return existingActions.FirstOrDefault(x => x.Task == parts[0] && x.Owner == owner && x.DueDate == due)
                        ?? new MeetingFollowUp(Guid.NewGuid(), parts[0], owner, due);
                }).ToArray();
            var attendees = Field("참석자");
            meeting = meeting with
            {
                Topic = Field("주제"), DateTime = Field("일시"), Attendees = attendees, Location = Field("장소"),
                Summary = Field("요약"), CompanyIntroductions = Field("회사소개"), Discussion = Field("논의사항"),
                Qa = Field("Q&A"), WrapUp = Field("마무리"), FollowUps = actions,
                ParticipantMetadata = attendees == meeting.Attendees ? meeting.ParticipantMetadata : null
            };
        }
        if (seminar is not null)
            seminar = seminar with
            {
                Author = Field("작성자"), Reviewer = Field("검토자"), Approver = Field("승인자"),
                TrainingName = Field("교육명"), TrainingDate = Field("교육일"), TrainingTime = Field("교육 시간"),
                Location = Field("장소"), Overview = Field("개요"), Sessions = Field("세션별 정리"),
                Qa = Field("Q&A"), Summary = Field("요약")
            };
        _meeting = meeting;
        _seminar = seminar;
        _workspace.UpdateStructured(_structuredStyle, meeting, seminar, saveRevision);
    }
}
