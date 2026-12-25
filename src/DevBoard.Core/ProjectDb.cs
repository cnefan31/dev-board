using DevBoard.Core.Entities;
using PicoDB;

namespace DevBoard.Core;

/// <summary>单个项目或注册库的数据访问入口（PicoDB 文档库）。</summary>
public sealed class ProjectDb : IDisposable
{
    public PicoDatabase Database { get; }
    public string Path { get; }
    public string DataDir { get; }
    public string UploadsDir { get; }
    public string LogsDir { get; }
    public ProjectEntity Project { get; }

    public PicoCollection<PlanEntity> Plans => Database.Collection(PlanEntitySchema.Instance);
    public PicoCollection<BugEntity> Bugs => Database.Collection(BugEntitySchema.Instance);
    public PicoCollection<ScriptEntity> Scripts => Database.Collection(ScriptEntitySchema.Instance);
    public PicoCollection<LinkEntity> Links => Database.Collection(LinkEntitySchema.Instance);
    public PicoCollection<TestRunEntity> TestRuns => Database.Collection(TestRunEntitySchema.Instance);
    public PicoCollection<AttachmentEntity> Attachments => Database.Collection(AttachmentEntitySchema.Instance);
    public PicoCollection<DocEntity> Docs => Database.Collection(DocEntitySchema.Instance);
    public PicoCollection<AcceptanceEntity> Acceptances => Database.Collection(AcceptanceEntitySchema.Instance);
    public PicoCollection<RequirementEntity> Requirements => Database.Collection(RequirementEntitySchema.Instance);
    public PicoCollection<ChangeLogEntity> ChangeLogs => Database.Collection(ChangeLogEntitySchema.Instance);
    public PicoCollection<ApprovalEntity> Approvals => Database.Collection(ApprovalEntitySchema.Instance);
    public PicoCollection<ScriptScheduleStateEntity> ScheduleStates => Database.Collection(ScriptScheduleStateEntitySchema.Instance);
    public PicoCollection<TriggerTokenEntity> TriggerTokens => Database.Collection(TriggerTokenEntitySchema.Instance);

    public ProjectDb(string path, ProjectEntity? project = null)
    {
        Project = project ?? new ProjectEntity { Id = "registry", Name = "registry", Path = path };
        Path = System.IO.Path.GetFullPath(path);
        DataDir = project == null ? Path : System.IO.Path.Combine(Path, Workspace.ProjectDataDirName);
        UploadsDir = System.IO.Path.Combine(DataDir, "uploads");
        LogsDir = System.IO.Path.Combine(DataDir, "logs");
        Directory.CreateDirectory(UploadsDir);
        Directory.CreateDirectory(LogsDir);
        var dbFile = System.IO.Path.Combine(DataDir, project == null ? "registry.db" : "dev-board.db");
        Database = new PicoDatabase(dbFile);
        if (project == null)
        {
            Database.Collection(ProjectEntitySchema.Instance);
        }
        else
        {
            // 触碰所有集合以确保索引已创建
            _ = Plans; _ = Bugs; _ = Scripts; _ = Links; _ = TestRuns; _ = Attachments;
            _ = Docs; _ = Acceptances; _ = Requirements; _ = ChangeLogs; _ = Approvals;
            _ = ScheduleStates; _ = TriggerTokens;
        }
    }

    public void Dispose() => Database.Dispose();
}

/// <summary>管理注册库与各项目独立库（每项目一个 .dev-board/dev-board.db）。</summary>
public sealed class Workspace : IDisposable
{
    /// <summary>每项目数据目录名（来自 appsettings.json 的 Data:ProjectDataDir，默认 .dev-board）。</summary>
    public static string ProjectDataDirName = ".dev-board";

    private readonly object _gate = new();
    private readonly Dictionary<string, ProjectDb> _projectDbs = new(StringComparer.Ordinal);
    public ProjectDb Registry { get; }
    public string DataDir { get; }

    public Workspace(string? dataDir = null)
    {
        DataDir = dataDir ?? (Environment.GetEnvironmentVariable("DEVBOARD_DATA_DIR") is { Length: > 0 } env
            ? System.IO.Path.GetFullPath(env)
            : System.IO.Path.GetFullPath("data"));
        Directory.CreateDirectory(DataDir);
        Registry = new ProjectDb(DataDir);
    }

    public PicoCollection<ProjectEntity> Projects => Registry.Database.Collection(ProjectEntitySchema.Instance);

    public List<ProjectEntity> ListProjectsRaw() => Projects.Find().OrderByDescending("CreatedAt").ToList();

    public ProjectEntity? GetProjectRaw(string id) => Projects.FindById(id);

    public ProjectDb? GetProjectDb(string? projectId)
    {
        if (string.IsNullOrEmpty(projectId)) return null;
        lock (_gate)
        {
            if (_projectDbs.TryGetValue(projectId, out var cached)) return cached;
            var p = Projects.FindById(projectId);
            if (p == null) return null;
            var db = new ProjectDb(p.Path, p);
            _projectDbs[projectId] = db;
            return db;
        }
    }

    public List<ProjectDb> ListProjectDbs()
    {
        var result = new List<ProjectDb>();
        foreach (var p in ListProjectsRaw())
        {
            var db = GetProjectDb(p.Id);
            if (db != null) result.Add(db);
        }
        return result;
    }

    public void CloseProjectDbs(string projectId)
    {
        lock (_gate)
        {
            if (_projectDbs.Remove(projectId, out var db)) db.Dispose();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var db in _projectDbs.Values) db.Dispose();
            _projectDbs.Clear();
        }
        Registry.Dispose();
    }
}
