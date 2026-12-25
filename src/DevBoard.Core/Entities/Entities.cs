using PicoDB;

namespace DevBoard.Core.Entities;

/// <summary>项目登记（注册库 project 表唯一实体）</summary>
[Entity("project")]
public partial class ProjectEntity
{
    [Id] public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string? ClientRequestId { get; set; }
}

[Entity("plan")]
[Index("project_id")]
[Index("category")]
public partial class PlanEntity
{
    [Id] public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    public string Title { get; set; } = "";
    public string Category { get; set; } = "";
    public string Priority { get; set; } = "";
    public string Status { get; set; } = "planning";
    public string Config { get; set; } = "{}";
    public string CreatedAt { get; set; } = "";
    public string? UpdatedAt { get; set; }
    public string? ClientRequestId { get; set; }
}

[Entity("bug")]
[Index("project_id")]
[Index("plan_id")]
[Index("type")]
public partial class BugEntity
{
    [Id] public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    [Field("plan_id")] public string? PlanId { get; set; }
    public string Title { get; set; } = "";
    public string Type { get; set; } = "";
    public string Description { get; set; } = "";
    public string Steps { get; set; } = "";
    public string Actual { get; set; } = "";
    public string Expected { get; set; } = "";
    [Field("code_location")] public string CodeLocation { get; set; } = "";
    public string Source { get; set; } = "";
    [Field("related_bugs")] public string RelatedBugs { get; set; } = "[]";
    [Field("fix_info")] public string FixInfo { get; set; } = "{}";
    public string Env { get; set; } = "";
    public string Severity { get; set; } = "normal";
    public string Status { get; set; } = "open";
    public int Focus { get; set; }
    [Field("focus_reason")] public string FocusReason { get; set; } = "";
    [Field("raw_md")] public string RawMd { get; set; } = "";
    public int Archived { get; set; }
    public string? VerifiedAt { get; set; }
    [Field("ai_opinion")] public string AiOpinion { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string? UpdatedAt { get; set; }
    public string? ClientRequestId { get; set; }
}

[Entity("script")]
[Index("project_id")]
public partial class ScriptEntity
{
    [Id] public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Command { get; set; } = "";
    public string Description { get; set; } = "";
    public string Params { get; set; } = "{}";
    public int Timeout { get; set; } = 300;
    public string Gate { get; set; } = "none";
    [Field("secret_params")] public string SecretParams { get; set; } = "[]";
    public string Schedule { get; set; } = "";
    [Field("retry_policy")] public string RetryPolicy { get; set; } = "{}";
    public string Notify { get; set; } = "{}";
    [Field("params_schema")] public string ParamsSchema { get; set; } = "[]";
    public string Profiles { get; set; } = "[]";
    public string CreatedAt { get; set; } = "";
    public string? UpdatedAt { get; set; }
    public string? ClientRequestId { get; set; }
}

[Entity("link")]
[Index("project_id")]
[Index("script_id")]
public partial class LinkEntity
{
    [Id] public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    [Field("source_type")] public string SourceType { get; set; } = "";
    [Field("source_id")] public string SourceId { get; set; } = "";
    [Field("script_id")] public string ScriptId { get; set; } = "";
    [Field("relation_type")] public string RelationType { get; set; } = "regression";
    public string CreatedAt { get; set; } = "";
    public string? ClientRequestId { get; set; }
}

[Entity("test_run")]
[Index("project_id")]
[Index("script_id")]
[Index("bug_id")]
[Index("plan_id")]
public partial class TestRunEntity
{
    [Id] public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    [Field("script_id")] public string? ScriptId { get; set; }
    [Field("bug_id")] public string? BugId { get; set; }
    [Field("plan_id")] public string? PlanId { get; set; }
    [Field("test_case_id")] public string? TestCaseId { get; set; }
    public string Kind { get; set; } = "script";
    public string Status { get; set; } = "running";
    [Field("exit_code")] public int? ExitCode { get; set; }
    public string Output { get; set; } = "";
    [Field("script_snapshot")] public string ScriptSnapshot { get; set; } = "{}";
    [Field("duration_ms")] public int? DurationMs { get; set; }
    [Field("trigger_source")] public string TriggerSource { get; set; } = "manual";
    [Field("trigger_actor")] public string TriggerActor { get; set; } = "";
    public int Attempt { get; set; } = 1;
    [Field("max_attempts")] public int MaxAttempts { get; set; } = 1;
    [Field("params_json")] public string ParamsJson { get; set; } = "{}";
    [Field("env_fingerprint")] public string EnvFingerprint { get; set; } = "{}";
    public string Summary { get; set; } = "";
    [Field("log_path")] public string LogPath { get; set; } = "";
    public string StartedAt { get; set; } = "";
    public string? FinishedAt { get; set; }
    public string? ClientRequestId { get; set; }
}

[Entity("attachment")]
[Index("project_id")]
public partial class AttachmentEntity
{
    [Id] public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    [Field("owner_type")] public string OwnerType { get; set; } = "";
    [Field("owner_id")] public string OwnerId { get; set; } = "";
    public string Filename { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string CreatedAt { get; set; } = "";
}

[Entity("doc")]
[Index("project_id")]
[Index("category")]
public partial class DocEntity
{
    [Id] public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Path { get; set; } = "";
    public string Content { get; set; } = "";
    public long Size { get; set; }
    public string? Mtime { get; set; }
    public string CreatedAt { get; set; } = "";
    public string? UpdatedAt { get; set; }
    public string? ClientRequestId { get; set; }
}

[Entity("acceptance")]
[Index("project_id")]
[Index("series")]
[Index("id")]
public partial class AcceptanceEntity
{
    [Id] public string Key { get; set; } = "";
    public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    public string Series { get; set; } = "";
    public string Section { get; set; } = "";
    public string Must { get; set; } = "";
    public string Forbid { get; set; } = "";
    public string Method { get; set; } = "";
    public string Status { get; set; } = "";
    [Field("test_file")] public string TestFile { get; set; } = "";
    [Field("test_type")] public string TestType { get; set; } = "";
    [Field("test_status")] public string TestStatus { get; set; } = "";
    [Field("plan_ids")] public string PlanIds { get; set; } = "[]";
    [Field("bug_ids")] public string BugIds { get; set; } = "[]";
    public string CreatedAt { get; set; } = "";
    public string? UpdatedAt { get; set; }
    public string? ClientRequestId { get; set; }
}

[Entity("requirement")]
[Index("project_id")]
[Index("id")]
[Index("kind")]
public partial class RequirementEntity
{
    [Id] public string Key { get; set; } = "";
    public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    public string Kind { get; set; } = "requirement";
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string Status { get; set; } = "";
    public string Basis { get; set; } = "";
    [Field("impl_status")] public string ImplStatus { get; set; } = "";
    [Field("acceptance_raw")] public string AcceptanceRaw { get; set; } = "";
    [Field("acceptance_ids")] public string AcceptanceIds { get; set; } = "[]";
    public string Related { get; set; } = "";
    [Field("plan_ids")] public string PlanIds { get; set; } = "[]";
    [Field("bug_ids")] public string BugIds { get; set; } = "[]";
    public string Extra { get; set; } = "{}";
    public int Archived { get; set; }
    public string? VerifiedAt { get; set; }
    [Field("ai_opinion")] public string AiOpinion { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string? UpdatedAt { get; set; }
    public string? ClientRequestId { get; set; }
}

[Entity("change_log")]
[Index("project_id")]
public partial class ChangeLogEntity
{
    [Id] public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    public string Entity { get; set; } = "";
    [Field("entity_key")] public string EntityKey { get; set; } = "";
    [Field("entity_id")] public string EntityId { get; set; } = "";
    public string Action { get; set; } = "";
    public string Changes { get; set; } = "[]";
    public string Operator { get; set; } = "";
    public string CreatedAt { get; set; } = "";
}

[Entity("approval")]
[Index("project_id")]
[Index("status")]
public partial class ApprovalEntity
{
    [Id] public string Id { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    public string Entity { get; set; } = "";
    public string Action { get; set; } = "";
    [Field("target_id")] public string TargetId { get; set; } = "";
    public string Payload { get; set; } = "{}";
    public string Status { get; set; } = "pending";
    public string Reason { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string? DecidedAt { get; set; }
}

[Entity("script_schedule_state")]
public partial class ScriptScheduleStateEntity
{
    [Id] public string ScriptId { get; set; } = "";
    [Field("last_fired_minute")] public string? LastFiredMinute { get; set; }
    [Field("last_run_id")] public string? LastRunId { get; set; }
}

[Entity("trigger_token")]
public partial class TriggerTokenEntity
{
    [Id] public string TokenHash { get; set; } = "";
    [Field("project_id")] public string ProjectId { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
    public string? RevokedAt { get; set; }
}
