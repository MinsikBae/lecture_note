using System.Text.Json.Serialization;

namespace LectureNotes.Core;

public enum ReportStyle { Meeting, Partnering, SeminarBrief, SeminarFull }
public enum ReportLanguage { Korean, English }
public enum SupportedLanguage { Auto, English, Japanese, Chinese, Korean }
public enum CaptureSourceMode { Microphone, SystemAudio, Both }
public enum LiveTranscriptionMode { CostEfficient, Realtime }

public sealed record AppSettings
{
    public const int DefaultAutoPauseMinutes = 5;
    public const string ProductionModel = "gpt-6-luna";
    public const string DefaultTranscriptionModel = "gpt-transcribe";
    public const string ProductionReasoningEffort = "low";

    public string DefaultCompany { get; init; } = "";
    public string DefaultAuthor { get; init; } = "";
    public string DefaultReviewer { get; init; } = "";
    public string? StorageFolder { get; init; }
    public string? ExportFolder { get; init; }
    public string? LastExportFolder { get; init; }
    public SupportedLanguage SourceLanguage { get; init; }
    public CaptureSourceMode CaptureSource { get; init; }
    public LiveTranscriptionMode LiveMode { get; init; }
    public bool IntermediateReportsEnabled { get; init; } = true;
    public int IntermediateIntervalSeconds { get; init; } = 600;
    public bool AutoPauseEnabled { get; init; } = true;
    public int AutoPauseMinutes { get; init; } = DefaultAutoPauseMinutes;
    public double SilenceThreshold { get; init; } = 0.15;
    public int LiveChunkSeconds { get; init; } = 20;
    public bool RealtimePlaybackEnabled { get; init; } = true;
    public bool FinalTranscriptionEnabled { get; init; }
    public string FinalTranscriptionModel { get; init; } = DefaultTranscriptionModel;
    public string TranslationModel { get; init; } = ProductionModel;
    public string FinalReportModel { get; init; } = ProductionModel;
    public string IntermediateReportModel { get; init; } = ProductionModel;
    public string FinalReasoningEffort { get; init; } = ProductionReasoningEffort;
    public string? SkippedUpdateVersion { get; init; }
}

public sealed record AliasEntry
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Before { get; init; } = "";
    public string After { get; init; } = "";
    public bool Enabled { get; init; } = true;
}

public sealed record SavedLecture
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Title { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; init; } = DateTimeOffset.UtcNow;
    public int DurationSeconds { get; init; }
    public string? AudioPath { get; init; }
    public string SourceTranscript { get; init; } = "";
    public string TranslatedTranscript { get; init; } = "";
    public string FinalTranscript { get; init; } = "";
    public IReadOnlyList<IntermediateReport> IntermediateReports { get; init; } = [];
    public FinalReport? FinalReport { get; init; }
    public string? PendingCounterpartyName { get; init; }
    public MeetingReportDraft? MeetingReportDraft { get; init; }
    public SeminarReportDraft? SeminarReportDraft { get; init; }
    public UsageLedger? Usage { get; init; }
    public string? SessionFolderPath { get; init; }
    public IReadOnlyList<ReportRevision>? ReportRevisions { get; init; }
    public IReadOnlyList<TranscriptCorrection>? TranscriptCorrections { get; init; }
    public bool? NeedsFinalTranscription { get; init; }
    public string? PastedMinutes { get; init; }
}

public sealed record FinalReport
{
    public string Markdown { get; init; } = "";
    public string GeneratedBy { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public ReportStyle? Style { get; init; }
    public ReportLanguage? Language { get; init; }
    public bool? IsDetailedSummary { get; init; }
    public string? CounterpartyName { get; init; }
    [JsonPropertyName("bodyTemplateID")]
    public string? BodyTemplateId { get; init; }
    public string? BaseMarkdown { get; init; }
    public IReadOnlyList<ReportBodyVariant>? BodyVariants { get; init; }
}

public sealed record ReportBodyVariant(
    [property: JsonPropertyName("templateID")] string TemplateId, string Markdown, DateTimeOffset CreatedAt);

public sealed record IntermediateReport
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Markdown { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public int SourceCharacterCount { get; init; }
}

public sealed record MeetingReportDraft
{
    public string Author { get; init; } = "";
    public string Topic { get; init; } = "";
    public string DateTime { get; init; } = "";
    public string Attendees { get; init; } = "";
    public string Reviewer { get; init; } = "";
    public string Location { get; init; } = "";
    public string PastedMinutes { get; init; } = "";
    public string Summary { get; init; } = "";
    public string CompanyIntroductions { get; init; } = "";
    public string Discussion { get; init; } = "";
    public string Qa { get; init; } = "";
    public string WrapUp { get; init; } = "";
    public IReadOnlyList<MeetingFollowUp> FollowUps { get; init; } = [];
    public MeetingTimingMetadata? Timing { get; init; }
    public MeetingParticipants? ParticipantMetadata { get; init; }
}

public sealed record MeetingFollowUp(Guid Id, string Task, string Owner = "", string DueDate = "");
public sealed record MeetingTimingMetadata(string Origin = "unknown", DateTimeOffset? RecordingStartDate = null,
    int? DurationSeconds = null, bool IsStartDateUserProvided = false, bool IsEndTimeUserProvided = false);
public sealed record MeetingParticipantGroup(Guid Id, string Company, string Attendees);
public sealed record MeetingParticipants(MeetingParticipantGroup Own,
    IReadOnlyList<MeetingParticipantGroup> Counterparties, string LegacyAttendees = "", bool IsExplicit = false);

public sealed record SeminarReportDraft
{
    public string Author { get; init; } = "";
    public string Reviewer { get; init; } = "";
    public string Approver { get; init; } = "";
    public string DateTime { get; init; } = "";
    public string TrainingDate { get; init; } = "";
    public string TrainingTime { get; init; } = "";
    public string TargetCount { get; init; } = "";
    public string Location { get; init; } = "";
    public string Attendees { get; init; } = "";
    public string Materials { get; init; } = "";
    public string Instructors { get; init; } = "";
    public string TrainingName { get; init; } = "";
    public string Overview { get; init; } = "";
    public string Sessions { get; init; } = "";
    public string Qa { get; init; } = "";
    public string Summary { get; init; } = "";
    public string Category { get; init; } = "external";
}

public sealed record ReportRevision(Guid Id, DateTimeOffset SavedAt, string Reason, FinalReport? Report,
    MeetingReportDraft? MeetingDraft = null, SeminarReportDraft? SeminarDraft = null);
public sealed record TranscriptCorrection(string Original, string Replacement, string Reason, DateTimeOffset ApprovedAt);
public sealed record UsageLedger
{
    public IReadOnlyList<UsageRecord> Records { get; init; } = [];
}

public sealed record UsageRecord
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Provider { get; init; } = "OpenAI API";
    public string Operation { get; init; } = "";
    public string Model { get; init; } = "";
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
    public long? ReasoningTokens { get; init; }
    public long? CachedInputTokens { get; init; }
    public long? CacheWriteInputTokens { get; init; }
    public double AudioSeconds { get; init; }
    public bool IsEstimated { get; init; }
    public bool HasReturnedTokenCounts { get; init; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}
