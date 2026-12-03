using System;
using System.Windows;
using SQLExtended.Localization;

namespace SQLExtended.Search;

/// <summary>
/// View model wrapping a <see cref="SearchHitGroup"/> — every hit on one object — or a
/// <see cref="JobStepMatch"/>, for display in the results list.
///
/// Job steps are the one result that is not a database object: they have no schema, no database, and nothing
/// to script, so they are carried as a separate payload rather than squeezed into the object's schema/name
/// fields. <see cref="IsJobStep"/> is what every consumer branches on; the two Visibility properties exist so
/// the item template can swap its name line without a converter.
/// </summary>
internal sealed class SearchResultViewModel
{
    private readonly SearchHitGroup _group;
    private readonly JobStepMatch _jobStep;

    public SearchResultViewModel(SearchHitGroup group, string connectionKey, string connectionString)
    {
        _group = group;
        DatabaseName = group.DatabaseName;
        ConnectionKey = connectionKey;
        ConnectionString = connectionString;
    }

    public SearchResultViewModel(JobStepMatch jobStep, string connectionKey, string connectionString)
    {
        _jobStep = jobStep;
        // The step's *target* database, not one of the searched databases — the job itself lives in msdb.
        DatabaseName = jobStep.StepDatabase;
        ConnectionKey = connectionKey;
        ConnectionString = connectionString;
    }

    public bool IsJobStep => _jobStep != null;
    public JobStepMatch JobStep => _jobStep;

    /// <summary>The object and its hits, or null on a job step result.</summary>
    public SearchHitGroup Group => _group;

    /// <summary>How many places in this object matched. 1 unless the row collapsed several hits.</summary>
    public int HitCount => _group?.HitCount ?? 1;

    public Visibility ObjectNameVisibility => IsJobStep ? Visibility.Collapsed : Visibility.Visible;
    public Visibility JobNameVisibility => IsJobStep ? Visibility.Visible : Visibility.Collapsed;

    public string SchemaName => _group?.SchemaName;
    public string ObjectName => IsJobStep ? _jobStep.StepName : _group.ObjectName;
    public string ObjectType => IsJobStep ? "JobStep" : _group.Best.ObjectType;
    public string MatchLocation => IsJobStep ? _jobStep.MatchedIn : _group.Best.MatchLocation;
    public string MatchDetail => IsJobStep ? _jobStep.Snippet : _group.Best.MatchDetail;
    public string DatabaseName { get; }
    public string ConnectionKey { get; }
    public string ConnectionString { get; }

    // --- Table (ListView + GridView) display ---
    //
    // The old list row was two lines; the table needs one value per column. A job step has no schema and no
    // object, so its job stands in the schema slot (the job contains the step) and the step itself in the
    // object slot — the row reads "job / Step 3: …" the way the old name line did.

    /// <summary>Database column. A job step shows its target database when the subsystem has one, else blank.</summary>
    public string TableDatabase => DatabaseName ?? "";

    /// <summary>Schema column — the Agent job's name on a job step, because a step has no schema.</summary>
    public string TableSchema => IsJobStep ? (JobName ?? "") : (SchemaName ?? "");

    /// <summary>Object name column — "Step 3: Load facts" on a job step.</summary>
    public string TableObject => IsJobStep ? StepDisplay : (ObjectName ?? "");

    /// <summary>Type column, the same label the old row showed ("TABLE", "COLUMN · VIEW", "AGENT JOB STEP").</summary>
    public string TableType => TypeLabel;

    /// <summary>
    /// Match-on column: where the term matched, as a bare label rather than the old "Matched: …" sentence.
    /// An unknown location falls back to the raw <see cref="MatchLocation"/> (the match-other description the
    /// old row formatted already used it as a value).
    /// </summary>
    public string TableMatchOn => MatchLocation switch
    {
        "ObjectName" => Loc.Instance["L_Object_name_6b8bc88a"],
        "ColumnName" => Loc.Instance["L_Column_name_becd6dae"],
        "Definition" => Loc.Instance["L_Definition_bf1be2b7"],
        "Command" => Loc.Instance["L_Job_step_command_b5df4b59"],
        "StepName" => Loc.Instance["L_Step_name_2a08a6cc"],
        "JobName" => Loc.Instance["L_Job_name_9a81100c"],
        "JobStep" => Loc.Instance["L_Job_step_4e881502"],
        _ => MatchLocation
    };

    /// <summary>
    /// Detail column: the column name on a column hit, the command snippet on a job step command, and the
    /// collapsed "+N more hit(s)" count for a group that stands for several matches. Definition and object-name
    /// hits carry nothing useful beyond the name the other columns already show.
    /// </summary>
    public string TableDetail
    {
        get
        {
            string detail = MatchLocation switch
            {
                "ObjectName" or "Definition" or "StepName" or "JobName" or "JobStep" => "",
                _ => MatchDetail ?? ""
            };

            if (HitCount > 1)
            {
                string more = Loc.Instance.Format("Search_MoreHits", HitCount - 1);
                detail = string.IsNullOrEmpty(detail) ? more : $"{detail} {more}";
            }

            return detail;
        }
    }

    public bool IsColumnMatch => !IsJobStep && _group.IsColumnMatch;

    /// <summary>
    /// The <c>sys.objects</c> type Object Explorer should be walked to. A column hit belongs to its table, so
    /// the parent's type is the one that names the folder.
    /// </summary>
    public string RevealType => IsJobStep ? null : _group.EffectiveType;

    // --- Job step display ---

    public string JobName => _jobStep?.JobName;

    /// <summary>"Step 3: Load facts" — the step's addressable identity within its job.</summary>
    public string StepDisplay => IsJobStep ? Loc.Instance.Format("Search_StepDisplay", _jobStep.StepId, _jobStep.StepName) : "";

    /// <summary>Subsystem, target database and enabled state, parenthesised for the end of the name line.</summary>
    public string JobContext
    {
        get
        {
            string context = BuildJobContext();
            return string.IsNullOrEmpty(context) ? "" : $"  ({context})";
        }
    }

    private string BuildJobContext()
    {
        if (!IsJobStep) return "";

        string context = _jobStep.Subsystem ?? "";
        // database_name is only populated for TSQL steps; for the other subsystems it holds nothing useful.
        if (!string.IsNullOrEmpty(_jobStep.StepDatabase) && string.Equals(_jobStep.Subsystem, "TSQL", StringComparison.OrdinalIgnoreCase))
            context = string.IsNullOrEmpty(context) ? _jobStep.StepDatabase : $"{context} · {_jobStep.StepDatabase}";
        if (!_jobStep.JobEnabled)
        {
            string disabled = Loc.Instance["Search_Disabled"];
            context = string.IsNullOrEmpty(context) ? disabled : $"{context} · {disabled}";
        }
        return context;
    }

    // --- Shared display ---

    /// <summary>
    /// The name the row stands for — the column itself on a column match. What Copy Name copies and Find
    /// References searches for; the name line shows <see cref="ObjectName"/> instead (see <see cref="ColumnSuffix"/>).
    /// </summary>
    public string DisplayName => IsJobStep
        ? _jobStep.StepName
        : (IsColumnMatch ? _group.Best.MatchDetail : _group.ObjectName);

    /// <summary>
    /// ". column" after the table on a column match, so the name line reads db . schema . table . column. It
    /// used to show the column in the table's slot and then again as the suffix ("dbo . minimum .minimum"),
    /// which left the table named only in the small match line underneath — and a column search is mostly a
    /// list of the same few names on different tables. Separated by a space, like the other dots on the line.
    /// </summary>
    public string ColumnSuffix => IsColumnMatch ? $". {_group.Best.MatchDetail}" : "";

    public string QualifiedName => IsJobStep
        ? $"{_jobStep.JobName} — {StepDisplay}"
        : (IsColumnMatch
            ? $"{_group.SchemaName}.{_group.ObjectName}.{_group.Best.MatchDetail}"
            : $"{_group.SchemaName}.{_group.ObjectName}");

    public string TypeIcon => ObjectType switch
    {
        "U" => "📋",   // table
        "V" => "👁",   // view (eye)
        "P" => "⚙",          // procedure (gear)
        "FN" or "IF" or "TF" => "ƒ", // function
        "SN" => "↔",         // synonym
        "Column" => "📄", // column
        "JobStep" => "⏱",    // agent job step (stopwatch)
        _ => "□"             // generic square
    };

    /// <summary>"TABLE", "VIEW", … — and "COLUMN · VIEW" on a column match whose parent type is known.</summary>
    public string TypeLabel => IsColumnMatch && !string.IsNullOrWhiteSpace(_group.Best.ParentObjectType)
        ? Loc.Instance.Format("Search_TypeColumnOf", LabelFor(_group.Best.ParentObjectType.Trim()))
        : LabelFor(ObjectType);

    private static string LabelFor(string objectType) => objectType switch
    {
        "U" => Loc.Instance["Search_TypeTable"],
        "V" => Loc.Instance["Search_TypeView"],
        "P" => Loc.Instance["Search_TypeProcedure"],
        "FN" => Loc.Instance["Search_TypeScalarFunction"],
        "IF" => Loc.Instance["Search_TypeInlineFunction"],
        "TF" => Loc.Instance["Search_TypeTableFunction"],
        "SN" => Loc.Instance["Search_TypeSynonym"],
        "TT" => Loc.Instance["Search_TypeTableType"],
        "Column" => Loc.Instance["Search_TypeColumn"],
        "JobStep" => Loc.Instance["Search_TypeJobStep"],
        _ => objectType
    };

    /// <summary>
    /// One line saying where and how the row matched, plus how many other hits the row stands for. The count
    /// is what makes the collapse honest: a table listed once that matched four columns says so here.
    /// </summary>
    public string MatchDescription
    {
        get
        {
            string description = MatchLocation switch
            {
                "ObjectName" => Loc.Instance["Search_MatchObjectName"],
                "ColumnName" => Loc.Instance["Search_MatchColumnName"],   // the table is on the name line now
                "Definition" => string.IsNullOrEmpty(_group?.Best.MatchDetail)
                    ? Loc.Instance["Search_MatchDefinition"]
                    : Loc.Instance.Format("Search_MatchDefinitionDetail", _group.Best.MatchDetail.Trim()),
                "Command" => string.IsNullOrEmpty(_jobStep?.Snippet)
                    ? Loc.Instance["Search_MatchJobCommand"]
                    : Loc.Instance.Format("Search_MatchJobCommandDetail", _jobStep.Snippet),
                "StepName" => Loc.Instance["Search_MatchStepName"],
                "JobName" => Loc.Instance.Format("Search_MatchJobName", _jobStep?.JobName),
                "JobStep" => Loc.Instance["Search_MatchJobStep"],
                _ => Loc.Instance.Format("Search_MatchOther", MatchLocation)
            };

            if (HitCount > 1)
                description += " " + Loc.Instance.Format("Search_MoreHits", HitCount - 1);

            return description;
        }
    }
}