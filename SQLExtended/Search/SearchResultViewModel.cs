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