using System;
using System.Collections.Generic;
using System.Linq;
using SQLExtended.Localization;

namespace SQLExtended.IntelliSense;

/// <summary>
/// The kind of value a built-in function argument expects, when it draws from a
/// known fixed set worth offering as completion (rather than an arbitrary expression).
/// </summary>
internal enum SqlArgKind
{
    None,
    DataType,
    DatePart
}

/// <summary>
/// A suggestion offered for a function argument position (a data type or a datepart).
/// </summary>
internal sealed class SqlArgSuggestion
{
    public SqlArgSuggestion(string name, string detail, string sortKey)
    {
        Name = name;
        Detail = detail;
        SortKey = sortKey ?? name;
    }

    public string Name { get; }
    public string Detail { get; }
    public string SortKey { get; }
}

/// <summary>
/// A single parameter of a built-in T-SQL function, used for signature help and
/// the parenthesized signature shown in completion suffixes.
/// </summary>
internal sealed class BuiltInParam
{
    public BuiltInParam(string name, bool isOptional)
    {
        Name = name;
        IsOptional = isOptional;
    }

    public string Name { get; }
    public bool IsOptional { get; }

    /// <summary>Display form, wrapping optional params in square brackets.</summary>
    public string Display => IsOptional ? $"[{Name}]" : Name;
}

/// <summary>
/// Describes a built-in T-SQL function (e.g. GETDATE, DATEADD, STRING_SPLIT) for
/// IntelliSense completion and signature help. These are not stored in the schema
/// cache — they are intrinsic to the language and available without a connection.
/// </summary>
internal sealed class SqlBuiltInFunction
{
    public SqlBuiltInFunction(
        string name, string category, string returnType, string description,
        IReadOnlyList<BuiltInParam> parameters, bool requiresParentheses)
    {
        Name = name;
        Category = category;
        ReturnType = returnType;
        Description = description;
        Parameters = parameters;
        RequiresParentheses = requiresParentheses;
    }

    public string Name { get; }
    public string Category { get; }
    public string ReturnType { get; }
    public string Description { get; }
    public IReadOnlyList<BuiltInParam> Parameters { get; }

    /// <summary>
    /// True for ordinary functions called with parentheses (even no-argument ones
    /// like GETDATE()). False for niladic functions that take no parentheses at all
    /// (e.g. CURRENT_TIMESTAMP, SESSION_USER).
    /// </summary>
    public bool RequiresParentheses { get; }

    /// <summary>
    /// The full signature, e.g. "DATEADD(datepart, number, date)" or "GETDATE()"
    /// or "CURRENT_TIMESTAMP".
    /// </summary>
    public string Signature => RequiresParentheses
        ? $"{Name}({string.Join(", ", Parameters.Select(p => p.Display))})"
        : Name;
}

/// <summary>
/// Catalog of built-in T-SQL functions for IntelliSense. Covers the documented
/// function categories: aggregate, analytic, ranking, conversion, date/time,
/// logical, mathematical, string, JSON, security, system, and metadata.
/// </summary>
internal static class SqlBuiltInFunctions
{
    private static readonly List<SqlBuiltInFunction> _all = Build();

    private static readonly Dictionary<string, SqlBuiltInFunction> _byName =
        BuildIndex(_all);

    public static IReadOnlyList<SqlBuiltInFunction> All => _all;

    /// <summary>
    /// Looks up a built-in function by name, case-insensitively. Returns null if
    /// the name is not a known built-in. Niladic functions (no parentheses) are
    /// included but won't surface in signature help since they take no arguments.
    /// </summary>
    public static SqlBuiltInFunction Find(string name)
    {
        if (string.IsNullOrEmpty(name))
            return null;
        return _byName.TryGetValue(name, out var fn) ? fn : null;
    }

    /// <summary>
    /// Returns the kind of value expected at the given (zero-based) argument position
    /// of a built-in function, when that position draws from a fixed set worth offering
    /// as completion. CAST/PARSE-style "expr AS type" data-type detection is handled by
    /// the caller, since it depends on the AS keyword rather than the comma position.
    /// </summary>
    public static SqlArgKind GetArgumentKind(string functionName, int argIndex)
    {
        if (string.IsNullOrEmpty(functionName))
            return SqlArgKind.None;

        switch (functionName.ToUpperInvariant())
        {
            // first argument is a data type
            case "CONVERT":
            case "TRY_CONVERT":
                return argIndex == 0 ? SqlArgKind.DataType : SqlArgKind.None;

            // first argument is a datepart (year, month, day, …)
            case "DATEADD":
            case "DATEDIFF":
            case "DATEDIFF_BIG":
            case "DATENAME":
            case "DATEPART":
            case "DATETRUNC":
            case "DATE_BUCKET":
                return argIndex == 0 ? SqlArgKind.DatePart : SqlArgKind.None;

            default:
                return SqlArgKind.None;
        }
    }

    /// <summary>
    /// Functions whose data type is supplied after an AS keyword: CAST(expr AS type),
    /// PARSE(string AS type [, culture]).
    /// </summary>
    public static bool UsesAsDataType(string functionName)
    {
        if (string.IsNullOrEmpty(functionName))
            return false;
        switch (functionName.ToUpperInvariant())
        {
            case "CAST":
            case "TRY_CAST":
            case "PARSE":
            case "TRY_PARSE":
                return true;
            default:
                return false;
        }
    }

    /// <summary>T-SQL data types, offered after CONVERT( / CAST(… AS / DECLARE.</summary>
    public static IReadOnlyList<SqlArgSuggestion> DataTypes { get; } = BuildDataTypes();

    /// <summary>Datepart names and common abbreviations, offered as the first arg of DATEADD etc.</summary>
    public static IReadOnlyList<SqlArgSuggestion> DateParts { get; } = BuildDateParts();

    private static List<SqlArgSuggestion> BuildDataTypes()
    {
        // detail shows the parameterized form where relevant.
        SqlArgSuggestion T(string name, string detail = null) => new SqlArgSuggestion(name, detail ?? Loc.Instance["L_Data_type_ee503fe5"], name);
        return new List<SqlArgSuggestion>
        {
            T("bigint"), T("int"), T("smallint"), T("tinyint"), T("bit"),
            T("decimal", "decimal(p, s)"), T("numeric", "numeric(p, s)"),
            T("money"), T("smallmoney"), T("float", "float(n)"), T("real"),
            T("date"), T("datetime"), T("datetime2", "datetime2(n)"), T("smalldatetime"),
            T("datetimeoffset", "datetimeoffset(n)"), T("time", "time(n)"),
            T("char", "char(n)"), T("varchar", "varchar(n | max)"), T("text"),
            T("nchar", "nchar(n)"), T("nvarchar", "nvarchar(n | max)"), T("ntext"),
            T("binary", "binary(n)"), T("varbinary", "varbinary(n | max)"), T("image"),
            T("uniqueidentifier"), T("xml"), T("sql_variant"), T("sysname"),
            T("rowversion"), T("hierarchyid"), T("geography"), T("geometry"),
        };
    }

    private static List<SqlArgSuggestion> BuildDateParts()
    {
        // SortKey "0…" keeps canonical names above abbreviations.
        SqlArgSuggestion Canon(string name, string abbrevs) => new SqlArgSuggestion(name, $"datepart · {abbrevs}", "0_" + name);
        SqlArgSuggestion Abbr(string name, string ofWhich) => new SqlArgSuggestion(name, $"datepart · {ofWhich}", "1_" + name);
        return new List<SqlArgSuggestion>
        {
            Canon("year", "yy, yyyy"), Canon("quarter", "qq, q"), Canon("month", "mm, m"),
            Canon("dayofyear", "dy, y"), Canon("day", "dd, d"),
            Canon("week", "wk, ww"), Canon("weekday", "dw"), Canon("iso_week", "isowk, isoww"),
            Canon("hour", "hh"), Canon("minute", "mi, n"), Canon("second", "ss, s"),
            Canon("millisecond", "ms"), Canon("microsecond", "mcs"), Canon("nanosecond", "ns"),
            Canon("tzoffset", "tz"),
            Abbr("yyyy", "year"), Abbr("qq", "quarter"), Abbr("mm", "month"),
            Abbr("dd", "day"), Abbr("wk", "week"), Abbr("dw", "weekday"),
            Abbr("hh", "hour"), Abbr("mi", "minute"), Abbr("ss", "second"), Abbr("ms", "millisecond"),
        };
    }

    private static Dictionary<string, SqlBuiltInFunction> BuildIndex(List<SqlBuiltInFunction> all)
    {
        var dict = new Dictionary<string, SqlBuiltInFunction>(StringComparer.OrdinalIgnoreCase);
        foreach (var fn in all)
            dict[fn.Name] = fn; // last wins on dupes
        return dict;
    }

    // --- Authoring helpers -------------------------------------------------

    /// <summary>
    /// Defines a parenthesized function. Each param spec is a parameter name;
    /// append "?" to mark it optional (e.g. "length?").
    /// </summary>
    private static SqlBuiltInFunction F(string name, string category, string ret, string desc, params string[] paramSpecs)
    {
        var ps = new List<BuiltInParam>(paramSpecs.Length);
        foreach (var spec in paramSpecs)
        {
            bool optional = spec.EndsWith("?", StringComparison.Ordinal);
            string pname = optional ? spec.Substring(0, spec.Length - 1) : spec;
            ps.Add(new BuiltInParam(pname, optional));
        }
        return new SqlBuiltInFunction(name, category, ret, desc, ps, requiresParentheses: true);
    }

    /// <summary>Defines a niladic function/constant that takes no parentheses.</summary>
    private static SqlBuiltInFunction N(string name, string category, string ret, string desc)
        => new SqlBuiltInFunction(name, category, ret, desc, Array.Empty<BuiltInParam>(), requiresParentheses: false);

    private static List<SqlBuiltInFunction> Build()
    {
        string Agg = Loc.Instance["L_Aggregate_6a8e8189"];
        string Analytic = Loc.Instance["L_Analytic_bf4be597"];
        string Ranking = Loc.Instance["L_Ranking_3937bb62"];
        string Conv = Loc.Instance["L_Conversion_9151f843"];
        string DateTime = Loc.Instance["L_Date_Time_853aab7f"];
        string Logical = Loc.Instance["L_Logical_122f1700"];
        string Math = Loc.Instance["L_Mathematical_6b2c8125"];
        string Str = Loc.Instance["L_String_3df63b7a"];
        string Json = Loc.Instance["L_JSON_031a4e76"];
        string NullFn = Loc.Instance["L_Null_Handling_de3ce632"];
        string Security = Loc.Instance["L_Security_f25ce1b8"];
        string System = Loc.Instance["L_System_bc0792d8"];
        string Meta = Loc.Instance["L_Metadata_251edc0e"];
        string Cursor = Loc.Instance["L_Cursor_2239943c"];

        return new List<SqlBuiltInFunction>
        {
            // --- Aggregate ---
            F("AVG", Agg, "numeric", Loc.Instance["L_Returns_the_average_of_the_values_in_a_gro_7c8d3175"], "expression"),
            F("CHECKSUM_AGG", Agg, "int", Loc.Instance["L_Returns_the_checksum_of_the_values_in_a_gr_640ca451"], "expression"),
            F("COUNT", Agg, "int", Loc.Instance["L_Returns_the_number_of_items_in_a_group_76cfed6c"], "expression"),
            F("COUNT_BIG", Agg, "bigint", Loc.Instance["L_Returns_the_number_of_items_in_a_group_as_ab4f9799"], "expression"),
            F("GROUPING", Agg, "tinyint", Loc.Instance["L_Indicates_whether_a_column_in_a_GROUP_BY_l_dc4e08fb"], "column_expression"),
            F("GROUPING_ID", Agg, "int", Loc.Instance["L_Computes_the_level_of_grouping_for_a_set_o_30b39107"], "column_expression", "...?"),
            F("MAX", Agg, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_the_maximum_value_in_a_group_0c493184"], "expression"),
            F("MIN", Agg, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_the_minimum_value_in_a_group_eb2e105f"], "expression"),
            F("STDEV", Agg, "float", Loc.Instance["L_Returns_the_statistical_standard_deviation_dabe1ff4"], "expression"),
            F("STDEVP", Agg, "float", Loc.Instance["L_Returns_the_population_standard_deviation_35e9fb67"], "expression"),
            F("STRING_AGG", Agg, "nvarchar", Loc.Instance["L_Concatenates_values_from_rows_into_a_singl_3b5d0ee8"], "expression", "separator"),
            F("SUM", Agg, "numeric", Loc.Instance["L_Returns_the_sum_of_all_values_in_the_expre_286c80d8"], "expression"),
            F("VAR", Agg, "float", Loc.Instance["L_Returns_the_statistical_variance_of_all_va_c3f8786a"], "expression"),
            F("VARP", Agg, "float", Loc.Instance["L_Returns_the_statistical_population_varianc_009cf2e1"], "expression"),
            F("APPROX_COUNT_DISTINCT", Agg, "bigint", Loc.Instance["L_Returns_the_approximate_number_of_unique_n_458da062"], "expression"),

            // --- Analytic / Window ---
            F("CUME_DIST", Analytic, "float", Loc.Instance["L_Calculates_the_cumulative_distribution_of_40ec146f"]),
            F("FIRST_VALUE", Analytic, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_the_first_value_in_an_ordered_set_23984f30"], "scalar_expression"),
            F("LAST_VALUE", Analytic, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_the_last_value_in_an_ordered_set_o_cae1d97b"], "scalar_expression"),
            F("LAG", Analytic, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Accesses_a_value_from_a_previous_row_witho_d4fec002"], "scalar_expression", "offset?", "default?"),
            F("LEAD", Analytic, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Accesses_a_value_from_a_following_row_with_0d637e2e"], "scalar_expression", "offset?", "default?"),
            F("PERCENTILE_CONT", Analytic, "float", Loc.Instance["L_Calculates_a_percentile_based_on_a_continu_6ffda680"], "numeric_literal"),
            F("PERCENTILE_DISC", Analytic, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Calculates_a_percentile_based_on_a_discret_b0c675cc"], "numeric_literal"),
            F("PERCENT_RANK", Analytic, "float", Loc.Instance["L_Calculates_the_relative_rank_of_a_row_with_43e4e705"]),

            // --- Ranking ---
            F("RANK", Ranking, "bigint", Loc.Instance["L_Returns_the_rank_of_each_row_within_a_part_c3049102"]),
            F("DENSE_RANK", Ranking, "bigint", Loc.Instance["L_Returns_the_rank_of_each_row_within_a_part_50730c2c"]),
            F("NTILE", Ranking, "bigint", Loc.Instance["L_Distributes_the_rows_into_a_specified_numb_ec2426d3"], "integer_expression"),
            F("ROW_NUMBER", Ranking, "bigint", Loc.Instance["L_Returns_the_sequential_number_of_a_row_wit_51f0499b"]),

            // --- Conversion ---
            F("CAST", Conv, Loc.Instance["L_target_type_a61bc986"], Loc.Instance["L_Converts_an_expression_from_one_data_type_0a5b149e"], "expression AS data_type"),
            F("CONVERT", Conv, Loc.Instance["L_target_type_a61bc986"], Loc.Instance["L_Converts_an_expression_from_one_data_type_c36bac85"], "data_type", "expression", "style?"),
            F("PARSE", Conv, Loc.Instance["L_target_type_a61bc986"], Loc.Instance["L_Converts_a_string_to_a_date_time_or_number_f1d6b091"], "string_value AS data_type", "culture?"),
            F("TRY_CAST", Conv, Loc.Instance["L_target_type_a61bc986"], Loc.Instance["L_Converts_an_expression_returning_NULL_on_f_d9f3881d"], "expression AS data_type"),
            F("TRY_CONVERT", Conv, Loc.Instance["L_target_type_a61bc986"], Loc.Instance["L_Converts_an_expression_returning_NULL_on_f_d9f3881d"], "data_type", "expression", "style?"),
            F("TRY_PARSE", Conv, Loc.Instance["L_target_type_a61bc986"], Loc.Instance["L_Parses_a_string_to_a_date_time_or_number_r_e74949a4"], "string_value AS data_type", "culture?"),

            // --- Date / Time ---
            N("CURRENT_TIMESTAMP", DateTime, "datetime", Loc.Instance["L_Returns_the_current_database_system_timest_8746e950"]),
            F("SYSDATETIME", DateTime, "datetime2", Loc.Instance["L_Returns_the_current_database_system_date_a_d9e849b3"]),
            F("SYSDATETIMEOFFSET", DateTime, "datetimeoffset", Loc.Instance["L_Returns_the_current_system_date_and_time_w_1d3c2692"]),
            F("SYSUTCDATETIME", DateTime, "datetime2", Loc.Instance["L_Returns_the_current_UTC_database_system_da_e6b1e5bf"]),
            F("GETDATE", DateTime, "datetime", Loc.Instance["L_Returns_the_current_database_system_date_a_55a47894"]),
            F("GETUTCDATE", DateTime, "datetime", Loc.Instance["L_Returns_the_current_UTC_database_system_da_e6b1e5bf"]),
            F("DATENAME", DateTime, "nvarchar", Loc.Instance["L_Returns_a_string_representing_the_specifie_07ff2de0"], "datepart", "date"),
            F("DATEPART", DateTime, "int", Loc.Instance["L_Returns_an_integer_representing_the_specif_2fbafa99"], "datepart", "date"),
            F("DAY", DateTime, "int", Loc.Instance["L_Returns_the_day_of_month_part_of_the_speci_60779cd7"], "date"),
            F("MONTH", DateTime, "int", Loc.Instance["L_Returns_the_month_part_of_the_specified_da_a2452f9f"], "date"),
            F("YEAR", DateTime, "int", Loc.Instance["L_Returns_the_year_part_of_the_specified_dat_2dfc4fdb"], "date"),
            F("DATEADD", DateTime, Loc.Instance["L_date_type_07e04af3"], Loc.Instance["L_Adds_an_interval_to_a_date_and_returns_the_850b0c00"], "datepart", "number", "date"),
            F("DATEDIFF", DateTime, "int", Loc.Instance["L_Returns_the_count_of_datepart_boundaries_c_f4173df2"], "datepart", "startdate", "enddate"),
            F("DATEDIFF_BIG", DateTime, "bigint", Loc.Instance["L_Returns_the_count_of_datepart_boundaries_c_90c3d0de"], "datepart", "startdate", "enddate"),
            F("DATETRUNC", DateTime, Loc.Instance["L_date_type_07e04af3"], Loc.Instance["L_Truncates_a_date_time_value_to_the_specifi_180e3af3"], "datepart", "date"),
            F("DATE_BUCKET", DateTime, Loc.Instance["L_date_type_07e04af3"], Loc.Instance["L_Returns_the_date_time_at_the_start_of_the_06949df6"], "datepart", "number", "date", "origin?"),
            F("EOMONTH", DateTime, "date", Loc.Instance["L_Returns_the_last_day_of_the_month_containi_584323db"], "start_date", "month_to_add?"),
            F("SWITCHOFFSET", DateTime, "datetimeoffset", Loc.Instance["L_Changes_the_time_zone_offset_of_a_datetime_5d4066f1"], "datetimeoffset", "time_zone"),
            F("TODATETIMEOFFSET", DateTime, "datetimeoffset", Loc.Instance["L_Combines_a_datetime2_value_with_a_time_zon_bcad2141"], "expression", "time_zone"),
            F("ISDATE", DateTime, "int", Loc.Instance["L_Returns_1_if_the_expression_is_a_valid_dat_a314fb6e"], "expression"),
            F("DATEFROMPARTS", DateTime, "date", Loc.Instance["L_Builds_a_date_from_year_month_and_day_part_9cd0b280"], "year", "month", "day"),
            F("DATETIMEFROMPARTS", DateTime, "datetime", Loc.Instance["L_Builds_a_datetime_from_date_and_time_parts_32a37ceb"], "year", "month", "day", "hour", "minute", "seconds", "milliseconds"),
            F("DATETIME2FROMPARTS", DateTime, "datetime2", Loc.Instance["L_Builds_a_datetime2_from_date_and_time_part_17041597"], "year", "month", "day", "hour", "minute", "seconds", "fractions", "precision"),
            F("DATETIMEOFFSETFROMPARTS", DateTime, "datetimeoffset", Loc.Instance["L_Builds_a_datetimeoffset_from_its_parts_6580eaa3"], "year", "month", "day", "hour", "minute", "seconds", "fractions", "hour_offset", "minute_offset", "precision"),
            F("SMALLDATETIMEFROMPARTS", DateTime, "smalldatetime", Loc.Instance["L_Builds_a_smalldatetime_from_date_and_time_1d10a132"], "year", "month", "day", "hour", "minute"),
            F("TIMEFROMPARTS", DateTime, "time", Loc.Instance["L_Builds_a_time_value_from_its_parts_d5ab5c99"], "hour", "minute", "seconds", "fractions", "precision"),
            F("CURRENT_TIMEZONE", DateTime, "varchar", Loc.Instance["L_Returns_the_name_of_the_time_zone_observed_f7ba562b"]),
            F("CURRENT_TIMEZONE_ID", DateTime, "varchar", Loc.Instance["L_Returns_the_ID_of_the_time_zone_observed_b_b238f363"]),

            // --- Logical ---
            F("CHOOSE", Logical, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_the_item_at_the_specified_index_fr_45a2dd4a"], "index", "val_1", "val_2", "...?"),
            F("IIF", Logical, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_one_of_two_values_depending_on_whe_e0458a3e"], "boolean_expression", "true_value", "false_value"),
            F("GREATEST", Logical, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_the_maximum_value_from_a_list_of_o_8257a071"], "expression1", "...?"),
            F("LEAST", Logical, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_the_minimum_value_from_a_list_of_o_b5ea7e75"], "expression1", "...?"),

            // --- Null handling ---
            F("ISNULL", NullFn, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Replaces_NULL_with_the_specified_replaceme_1926a2d7"], "check_expression", "replacement_value"),
            F("COALESCE", NullFn, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_the_first_non_null_expression_in_t_4995a0fc"], "expression1", "expression2", "...?"),
            F("NULLIF", NullFn, Loc.Instance["L_expr_type_c141990b"], Loc.Instance["L_Returns_NULL_if_the_two_expressions_are_eq_c680d063"], "expression1", "expression2"),

            // --- Mathematical ---
            F("ABS", Math, "numeric", Loc.Instance["L_Returns_the_absolute_positive_value_of_a_n_bf9b2225"], "numeric_expression"),
            F("ACOS", Math, "float", Loc.Instance["L_Returns_the_angle_whose_cosine_is_the_spec_badcf0fc"], "float_expression"),
            F("ASIN", Math, "float", Loc.Instance["L_Returns_the_angle_whose_sine_is_the_specif_cb10ce11"], "float_expression"),
            F("ATAN", Math, "float", Loc.Instance["L_Returns_the_angle_whose_tangent_is_the_spe_568882e5"], "float_expression"),
            F("ATN2", Math, "float", Loc.Instance["L_Returns_the_angle_between_the_positive_x_a_90bd8cab"], "float_y", "float_x"),
            F("CEILING", Math, "numeric", Loc.Instance["L_Returns_the_smallest_integer_greater_than_2b36459b"], "numeric_expression"),
            F("COS", Math, "float", Loc.Instance["L_Returns_the_trigonometric_cosine_of_the_sp_643eaa42"], "float_expression"),
            F("COT", Math, "float", Loc.Instance["L_Returns_the_trigonometric_cotangent_of_the_575576f3"], "float_expression"),
            F("DEGREES", Math, "numeric", Loc.Instance["L_Converts_radians_to_degrees_f9e5e1ff"], "numeric_expression"),
            F("EXP", Math, "float", Loc.Instance["L_Returns_the_exponential_value_e_x_of_the_s_dcb32614"], "float_expression"),
            F("FLOOR", Math, "numeric", Loc.Instance["L_Returns_the_largest_integer_less_than_or_e_506a234c"], "numeric_expression"),
            F("LOG", Math, "float", Loc.Instance["L_Returns_the_natural_logarithm_or_logarithm_b55ccc7a"], "float_expression", "base?"),
            F("LOG10", Math, "float", Loc.Instance["L_Returns_the_base_10_logarithm_of_the_speci_800ef2aa"], "float_expression"),
            F("PI", Math, "float", Loc.Instance["L_Returns_the_constant_value_of_pi_77d41acf"]),
            F("POWER", Math, "numeric", Loc.Instance["L_Returns_the_value_raised_to_the_specified_1b93c08d"], "float_expression", "y"),
            F("RADIANS", Math, "numeric", Loc.Instance["L_Converts_degrees_to_radians_aefa04aa"], "numeric_expression"),
            F("RAND", Math, "float", Loc.Instance["L_Returns_a_pseudo_random_float_between_0_an_f1020dbc"], "seed?"),
            F("ROUND", Math, "numeric", Loc.Instance["L_Rounds_a_number_to_the_specified_length_or_c2cf8da1"], "numeric_expression", "length", "function?"),
            F("SIGN", Math, "numeric", Loc.Instance["L_Returns_the_sign_1_0_1_of_the_specified_va_2cfe5519"], "numeric_expression"),
            F("SIN", Math, "float", Loc.Instance["L_Returns_the_trigonometric_sine_of_the_spec_bb1a717e"], "float_expression"),
            F("SQRT", Math, "float", Loc.Instance["L_Returns_the_square_root_of_the_specified_v_b3259d47"], "float_expression"),
            F("SQUARE", Math, "float", Loc.Instance["L_Returns_the_square_of_the_specified_value_d26d57dc"], "float_expression"),
            F("TAN", Math, "float", Loc.Instance["L_Returns_the_trigonometric_tangent_of_the_s_bd83f462"], "float_expression"),

            // --- String ---
            F("ASCII", Str, "int", Loc.Instance["L_Returns_the_ASCII_code_of_the_leftmost_cha_6ffdae79"], "character_expression"),
            F("CHAR", Str, "char", Loc.Instance["L_Returns_the_character_for_the_specified_AS_681ce925"], "integer_expression"),
            F("CHARINDEX", Str, "int", Loc.Instance["L_Returns_the_starting_position_of_a_substri_65535243"], "expression_to_find", "expression_to_search", "start_location?"),
            F("CONCAT", Str, "string", Loc.Instance["L_Concatenates_two_or_more_values_into_one_s_fc3bbcac"], "string_value1", "string_value2", "...?"),
            F("CONCAT_WS", Str, "string", Loc.Instance["L_Concatenates_values_with_a_separator_skipp_ea36160e"], "separator", "argument1", "argument2", "...?"),
            F("DIFFERENCE", Str, "int", Loc.Instance["L_Returns_the_difference_between_the_SOUNDEX_0306db9e"], "character_expression1", "character_expression2"),
            F("FORMAT", Str, "nvarchar", Loc.Instance["L_Returns_a_value_formatted_with_the_specifi_37cba259"], "value", "format", "culture?"),
            F("LEFT", Str, "string", Loc.Instance["L_Returns_the_specified_number_of_characters_a224951e"], "character_expression", "integer_expression"),
            F("LEN", Str, "int", Loc.Instance["L_Returns_the_number_of_characters_of_a_stri_8253571f"], "string_expression"),
            F("LOWER", Str, "string", Loc.Instance["L_Returns_a_string_with_all_characters_conve_97e61062"], "character_expression"),
            F("LTRIM", Str, "string", Loc.Instance["L_Removes_leading_spaces_or_specified_charac_ef2378a5"], "character_expression", "characters?"),
            F("NCHAR", Str, "nchar", Loc.Instance["L_Returns_the_Unicode_character_for_the_spec_cd977e0a"], "integer_expression"),
            F("PATINDEX", Str, "int", Loc.Instance["L_Returns_the_starting_position_of_a_pattern_d384509a"], "pattern", "expression"),
            F("QUOTENAME", Str, "nvarchar", Loc.Instance["L_Returns_a_Unicode_string_with_delimiters_t_14fc43c6"], "character_string", "quote_character?"),
            F("REPLACE", Str, "string", Loc.Instance["L_Replaces_all_occurrences_of_a_substring_wi_2561761f"], "string_expression", "string_pattern", "string_replacement"),
            F("REPLICATE", Str, "string", Loc.Instance["L_Repeats_a_string_value_the_specified_numbe_f86b4611"], "string_expression", "integer_expression"),
            F("REVERSE", Str, "string", Loc.Instance["L_Returns_the_reverse_order_of_a_string_valu_3c3672a9"], "string_expression"),
            F("RIGHT", Str, "string", Loc.Instance["L_Returns_the_specified_number_of_characters_f28aa09f"], "character_expression", "integer_expression"),
            F("RTRIM", Str, "string", Loc.Instance["L_Removes_trailing_spaces_or_specified_chara_300922b0"], "character_expression", "characters?"),
            F("SOUNDEX", Str, "varchar", Loc.Instance["L_Returns_a_four_character_code_of_how_a_str_4f0a19af"], "character_expression"),
            F("SPACE", Str, "char", Loc.Instance["L_Returns_a_string_of_repeated_spaces_b3e70307"], "integer_expression"),
            F("STR", Str, "char", Loc.Instance["L_Returns_character_data_converted_from_a_nu_74bfbe71"], "float_expression", "length?", "decimal?"),
            F("STRING_ESCAPE", Str, "nvarchar", Loc.Instance["L_Escapes_special_characters_in_a_string_for_3f1b58df"], "text", "type"),
            F("STRING_SPLIT", Str, "table", Loc.Instance["L_Splits_a_string_into_rows_of_substrings_by_4e5751e1"], "string", "separator", "enable_ordinal?"),
            F("STUFF", Str, "string", Loc.Instance["L_Deletes_part_of_a_string_and_inserts_anoth_8a656640"], "character_expression", "start", "length", "replace_with"),
            F("SUBSTRING", Str, "string", Loc.Instance["L_Returns_part_of_a_string_starting_at_a_pos_887233ec"], "expression", "start", "length"),
            F("TRANSLATE", Str, "string", Loc.Instance["L_Replaces_characters_listed_in_one_set_with_30a53feb"], "inputString", "characters", "translations"),
            F("TRIM", Str, "string", Loc.Instance["L_Removes_leading_and_trailing_spaces_or_spe_c809509a"], "characters_from?", "string"),
            F("UNICODE", Str, "int", Loc.Instance["L_Returns_the_Unicode_code_point_of_the_firs_6a1bd793"], "ncharacter_expression"),
            F("UPPER", Str, "string", Loc.Instance["L_Returns_a_string_with_all_characters_conve_129f54c5"], "character_expression"),

            // --- JSON ---
            F("ISJSON", Json, "int", Loc.Instance["L_Tests_whether_a_string_contains_valid_JSON_7744884a"], "expression", "json_type_constraint?"),
            F("JSON_VALUE", Json, "nvarchar", Loc.Instance["L_Extracts_a_scalar_value_from_a_JSON_string_662ce371"], "expression", "path"),
            F("JSON_QUERY", Json, "nvarchar", Loc.Instance["L_Extracts_an_object_or_array_from_a_JSON_st_64c76cfd"], "expression", "path?"),
            F("JSON_MODIFY", Json, "nvarchar", Loc.Instance["L_Updates_the_value_of_a_property_in_a_JSON_3e6f751b"], "expression", "path", "newValue"),
            F("JSON_PATH_EXISTS", Json, "int", Loc.Instance["L_Tests_whether_a_specified_SQL_JSON_path_ex_670fc475"], "value_expression", "path"),
            F("JSON_OBJECT", Json, "nvarchar", Loc.Instance["L_Constructs_a_JSON_object_from_key_value_pa_1148733b"], "key:value?", "...?"),
            F("JSON_ARRAY", Json, "nvarchar", Loc.Instance["L_Constructs_a_JSON_array_from_a_list_of_val_ad57c5cd"], "value?", "...?"),
            F("OPENJSON", Json, "table", Loc.Instance["L_Parses_JSON_text_and_returns_objects_and_p_de24ab53"], "jsonExpression", "path?"),

            // --- Security ---
            N("CURRENT_USER", Security, "sysname", Loc.Instance["L_Returns_the_name_of_the_current_database_u_9ffbed8b"]),
            N("SESSION_USER", Security, "sysname", Loc.Instance["L_Returns_the_user_name_of_the_current_sessi_feaeacbe"]),
            N("SYSTEM_USER", Security, "sysname", Loc.Instance["L_Returns_the_login_name_of_the_current_secu_a51153f8"]),
            F("USER_NAME", Security, "nvarchar", Loc.Instance["L_Returns_the_database_user_name_from_a_spec_f549fbfb"], "id?"),
            F("USER_ID", Security, "int", Loc.Instance["L_Returns_the_database_user_ID_for_a_specifi_1edb9ea2"], "user?"),
            F("SUSER_NAME", Security, "nvarchar", Loc.Instance["L_Returns_the_login_name_for_a_specified_sec_d82f23af"], "server_user_id?"),
            F("SUSER_SNAME", Security, "nvarchar", Loc.Instance["L_Returns_the_login_name_from_a_security_ide_8fad597d"], "server_user_sid?"),
            F("SUSER_ID", Security, "int", Loc.Instance["L_Returns_the_login_identification_number_fo_255e93a0"], "login?"),
            F("SUSER_SID", Security, "varbinary", Loc.Instance["L_Returns_the_SID_for_a_specified_login_name_9f398cb3"], "login?", "Param2?"),
            F("IS_MEMBER", Security, "int", Loc.Instance["L_Indicates_whether_the_current_user_is_a_me_b385de15"], "group_or_role"),
            F("IS_ROLEMEMBER", Security, "int", Loc.Instance["L_Indicates_whether_a_principal_is_a_member_8c2c4e91"], "role", "database_principal?"),
            F("IS_SRVROLEMEMBER", Security, "int", Loc.Instance["L_Indicates_whether_a_login_is_a_member_of_t_5bfce1aa"], "role", "login?"),
            F("HAS_PERMS_BY_NAME", Security, "int", Loc.Instance["L_Returns_the_effective_permission_of_the_cu_d0921e85"], "securable", "securable_class", "permission", "sub_securable?", "sub_securable_class?"),
            N("ORIGINAL_LOGIN", Security, "sysname", Loc.Instance["L_Returns_the_original_login_name_that_conne_2c1f04db"]),
            F("DATABASE_PRINCIPAL_ID", Security, "int", Loc.Instance["L_Returns_the_ID_of_a_principal_in_the_curre_585811b6"], "principal_name?"),

            // --- System ---
            F("ERROR_LINE", System, "int", Loc.Instance["L_Returns_the_line_number_where_an_error_occ_65ed8cbd"]),
            F("ERROR_MESSAGE", System, "nvarchar", Loc.Instance["L_Returns_the_message_text_of_the_error_that_220cf442"]),
            F("ERROR_NUMBER", System, "int", Loc.Instance["L_Returns_the_number_of_the_error_that_cause_3a2dfe6b"]),
            F("ERROR_PROCEDURE", System, "nvarchar", Loc.Instance["L_Returns_the_name_of_the_procedure_where_an_4758dcbf"]),
            F("ERROR_SEVERITY", System, "int", Loc.Instance["L_Returns_the_severity_of_the_error_that_cau_2bd3a4e7"]),
            F("ERROR_STATE", System, "int", Loc.Instance["L_Returns_the_state_number_of_the_error_that_0760550c"]),
            F("FORMATMESSAGE", System, "nvarchar", Loc.Instance["L_Builds_a_message_from_an_existing_message_91a30452"], "msg_number_or_string", "param_value?", "...?"),
            F("ISNUMERIC", System, "int", Loc.Instance["L_Returns_1_if_the_expression_is_a_valid_num_af7e7cf0"], "expression"),
            F("NEWID", System, "uniqueidentifier", Loc.Instance["L_Creates_a_new_unique_identifier_GUID_eac2860b"]),
            F("NEWSEQUENTIALID", System, "uniqueidentifier", Loc.Instance["L_Creates_a_GUID_greater_than_any_previously_276dbefd"]),
            F("ROWCOUNT_BIG", System, "bigint", Loc.Instance["L_Returns_the_number_of_rows_affected_by_the_9ec01b6a"]),
            F("XACT_STATE", System, "smallint", Loc.Instance["L_Reports_the_transaction_state_of_the_curre_12002116"]),
            F("BINARY_CHECKSUM", System, "int", Loc.Instance["L_Returns_the_binary_checksum_over_a_row_or_d59f7358"], "expression", "...?"),
            F("CHECKSUM", System, "int", Loc.Instance["L_Returns_the_checksum_over_a_row_or_list_of_573617d2"], "expression", "...?"),
            F("COMPRESS", System, "varbinary", Loc.Instance["L_Compresses_the_input_using_the_GZIP_algori_6fd0b9c4"], "expression"),
            F("DECOMPRESS", System, "varbinary", Loc.Instance["L_Decompresses_GZIP_compressed_input_f758028b"], "expression"),
            F("CONTEXT_INFO", System, "varbinary", Loc.Instance["L_Returns_the_context_info_value_set_for_the_9064f1e1"]),
            F("SESSION_CONTEXT", System, "sql_variant", Loc.Instance["L_Returns_the_value_of_a_key_from_the_curren_66726b2d"], "key"),
            F("CONNECTIONPROPERTY", System, "sql_variant", Loc.Instance["L_Returns_a_property_of_the_connection_s_tra_8ca3a509"], "property"),
            F("CURRENT_REQUEST_ID", System, "smallint", Loc.Instance["L_Returns_the_ID_of_the_current_request_with_41b65257"]),
            F("HOST_ID", System, "char", Loc.Instance["L_Returns_the_workstation_identification_num_c5f896c3"]),
            F("HOST_NAME", System, "nvarchar", Loc.Instance["L_Returns_the_workstation_name_of_the_client_524835fb"]),
            F("APP_NAME", System, "nvarchar", Loc.Instance["L_Returns_the_application_name_for_the_curre_ab13009e"]),

            // --- Metadata ---
            F("COL_LENGTH", Meta, "smallint", Loc.Instance["L_Returns_the_defined_length_of_a_column_8627a5db"], "table", "column"),
            F("COL_NAME", Meta, "sysname", Loc.Instance["L_Returns_the_name_of_a_column_from_its_tabl_1ec58113"], "table_id", "column_id"),
            F("COLUMNPROPERTY", Meta, "int", Loc.Instance["L_Returns_information_about_a_column_or_proc_35498ba0"], "id", "column", "property"),
            F("DATABASEPROPERTYEX", Meta, "sql_variant", Loc.Instance["L_Returns_the_value_of_a_database_option_or_db27f4ea"], "database", "property"),
            F("DB_ID", Meta, "int", Loc.Instance["L_Returns_the_database_ID_for_a_specified_da_71bdfa22"], "database_name?"),
            F("DB_NAME", Meta, "nvarchar", Loc.Instance["L_Returns_the_database_name_for_a_specified_d975dcf4"], "database_id?"),
            F("FILE_ID", Meta, "smallint", Loc.Instance["L_Returns_the_file_ID_for_a_specified_logica_8092112e"], "file_name"),
            F("FILE_NAME", Meta, "nvarchar", Loc.Instance["L_Returns_the_logical_file_name_for_a_specif_7895e340"], "file_id"),
            F("OBJECT_DEFINITION", Meta, "nvarchar", Loc.Instance["L_Returns_the_T_SQL_source_text_of_a_module_fccccb4c"], "object_id"),
            F("OBJECT_ID", Meta, "int", Loc.Instance["L_Returns_the_database_object_ID_of_a_schema_92c728cd"], "object_name", "object_type?"),
            F("OBJECT_NAME", Meta, "sysname", Loc.Instance["L_Returns_the_name_of_a_schema_scoped_object_ae317709"], "object_id", "database_id?"),
            F("OBJECT_SCHEMA_NAME", Meta, "sysname", Loc.Instance["L_Returns_the_schema_name_of_a_schema_scoped_ce8ca8b0"], "object_id", "database_id?"),
            F("OBJECTPROPERTY", Meta, "int", Loc.Instance["L_Returns_information_about_schema_scoped_ob_f8de9119"], "id", "property"),
            F("OBJECTPROPERTYEX", Meta, "sql_variant", Loc.Instance["L_Returns_extended_information_about_schema_eb96e321"], "id", "property"),
            F("SCHEMA_ID", Meta, "int", Loc.Instance["L_Returns_the_schema_ID_for_a_specified_sche_9d8b6fbf"], "schema_name?"),
            F("SCHEMA_NAME", Meta, "sysname", Loc.Instance["L_Returns_the_schema_name_for_a_specified_sc_22b0fe53"], "schema_id?"),
            F("SCOPE_IDENTITY", Meta, "numeric", Loc.Instance["L_Returns_the_last_identity_value_inserted_i_a42c6479"]),
            F("IDENT_CURRENT", Meta, "numeric", Loc.Instance["L_Returns_the_last_identity_value_generated_3a39c717"], "table_name"),
            F("IDENT_INCR", Meta, "numeric", Loc.Instance["L_Returns_the_increment_value_of_the_identit_753473e7"], "table_or_view"),
            F("IDENT_SEED", Meta, "numeric", Loc.Instance["L_Returns_the_seed_value_of_the_identity_col_db05bf0a"], "table_or_view"),
            F("TYPE_ID", Meta, "int", Loc.Instance["L_Returns_the_ID_for_a_specified_data_type_n_57fa2ada"], "type_name"),
            F("TYPE_NAME", Meta, "sysname", Loc.Instance["L_Returns_the_data_type_name_for_a_specified_8d9007c7"], "type_id"),
            F("TYPEPROPERTY", Meta, "int", Loc.Instance["L_Returns_information_about_a_data_type_c3fb3837"], "type", "property"),

            // --- Cursor ---
            F("CURSOR_STATUS", Cursor, "smallint", Loc.Instance["L_Returns_the_state_of_a_cursor_for_a_given_9bf72ac9"], "scope", "name"),
        };
    }
}
