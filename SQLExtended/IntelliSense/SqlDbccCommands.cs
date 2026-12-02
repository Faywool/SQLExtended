using System;
using System.Collections.Generic;
using SQLExtended.Localization;

namespace SQLExtended.IntelliSense;

/// <summary>
/// Describes a DBCC (Database Console Command) for IntelliSense completion: its name,
/// category, a concise syntax hint, and a one-line description.
/// </summary>
internal sealed class DbccCommand
{
    public DbccCommand(string name, string category, string syntax, string description)
    {
        Name = name;
        Category = category;
        Syntax = syntax;
        Description = description;
    }

    public string Name { get; }
    public string Category { get; }
    public string Syntax { get; }
    public string Description { get; }
}

/// <summary>
/// Catalog of DBCC commands, offered after the user types "DBCC ". Covers the
/// documented validation, maintenance, informational, and miscellaneous commands,
/// plus a few widely-used undocumented ones (PAGE, IND, LOG, …).
/// </summary>
internal static class SqlDbccCommands
{
    private static readonly List<DbccCommand> _all = Build();

    private static readonly Dictionary<string, DbccCommand> _byName = BuildIndex(_all);

    public static IReadOnlyList<DbccCommand> All => _all;

    /// <summary>Looks up a DBCC command by name, case-insensitively. Null if unknown.</summary>
    public static DbccCommand Find(string name)
    {
        if (string.IsNullOrEmpty(name))
            return null;
        return _byName.TryGetValue(name, out var cmd) ? cmd : null;
    }

    private static Dictionary<string, DbccCommand> BuildIndex(List<DbccCommand> all)
    {
        var dict = new Dictionary<string, DbccCommand>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in all)
            dict[c.Name] = c;
        return dict;
    }

    private static DbccCommand C(string name, string category, string syntax, string description)
        => new DbccCommand(name, category, syntax, description);

    private static List<DbccCommand> Build()
    {
        string Validation = Loc.Instance["L_Validation_dd74d182"];
        string Maintenance = Loc.Instance["L_Maintenance_94de303b"];
        string Informational = Loc.Instance["L_Informational_eeecc3d4"];
        string Misc = Loc.Instance["L_Miscellaneous_5f2cbd10"];
        string Undocumented = Loc.Instance["L_Undocumented_8e8345d1"];

        return new List<DbccCommand>
        {
            // --- Validation ---
            C("CHECKALLOC", Validation, "( database [, NOINDEX | REPAIR] ) [WITH options]",
                Loc.Instance["L_Checks_the_consistency_of_disk_space_alloc_e9fbd06e"]),
            C("CHECKCATALOG", Validation, "( database ) [WITH NO_INFOMSGS]", Loc.Instance["L_Checks_catalog_consistency_within_the_spec_dfa26efb"]),
            C("CHECKCONSTRAINTS", Validation, "( table | constraint ) [WITH options]", Loc.Instance["L_Checks_the_integrity_of_one_or_more_constr_b942f068"]),
            C("CHECKDB", Validation, "( database [, REPAIR option] ) [WITH options]", Loc.Instance["L_Checks_the_logical_and_physical_integrity_292c5c01"]),
            C("CHECKFILEGROUP", Validation, "( [ filegroup [, NOINDEX] ] ) [WITH options]",
                Loc.Instance["L_Checks_the_allocation_and_structural_integ_35378212"]),
            C("CHECKIDENT", Validation, "( table [, { NORESEED | RESEED [, new_value] }] )",
                Loc.Instance["L_Checks_and_optionally_corrects_the_current_fc054e72"]),
            C("CHECKTABLE", Validation, "( table | view [, REPAIR option] ) [WITH options]",
                Loc.Instance["L_Checks_the_integrity_of_all_the_pages_and_0da82b18"]),

            // --- Maintenance ---
            C("CLEANTABLE", Maintenance, "( database, 'table | view' [, batch_size] )", Loc.Instance["L_Reclaims_space_after_dropping_variable_len_b9e115ac"]),
            C("DROPCLEANBUFFERS", Maintenance, "[WITH NO_INFOMSGS]", Loc.Instance["L_Removes_all_clean_buffers_from_the_buffer_b24fb950"]),
            C("FREEPROCCACHE", Maintenance, "[ ( plan_handle | sql_handle | pool_name ) ] [WITH NO_INFOMSGS]",
                Loc.Instance["L_Removes_plan_cache_entries_all_or_for_a_sp_51693a0b"]),
            C("FREESYSTEMCACHE", Maintenance, "( 'ALL' | 'pool_name' ) [WITH options]", Loc.Instance["L_Releases_unused_cache_entries_from_all_or_72041896"]),
            C("FREESESSIONCACHE", Maintenance, "[WITH NO_INFOMSGS]", Loc.Instance["L_Flushes_the_distributed_query_connection_c_729520ad"]),
            C("SHRINKDATABASE", Maintenance, "( database [, target_percent] [, { NOTRUNCATE | TRUNCATEONLY }] )",
                Loc.Instance["L_Shrinks_the_size_of_the_data_and_log_files_7350cc37"]),
            C("SHRINKFILE", Maintenance, "( { file_name | file_id } [, target_size] [, option] )",
                Loc.Instance["L_Shrinks_the_size_of_a_specified_data_or_lo_eae32b55"]),
            C("UPDATEUSAGE", Maintenance, "( database [, table [, index] ] ) [WITH options]",
                Loc.Instance["L_Reports_and_corrects_inaccurate_page_and_r_108cfe64"]),
            C("DBREINDEX", Maintenance, "( table [, index [, fillfactor] ] ) [WITH NO_INFOMSGS]",
                Loc.Instance["L_Rebuilds_one_or_more_indexes_for_a_table_d_4084ba94"]),
            C("SHOWCONTIG", Maintenance, "( [ table [, index] ] ) [WITH options]", Loc.Instance["L_Displays_fragmentation_information_depreca_d6a45d3f"]),

            // --- Informational ---
            C("INPUTBUFFER", Informational, "( session_id [, request_id] )", Loc.Instance["L_Displays_the_last_statement_sent_from_a_cl_60fe6992"]),
            C("OUTPUTBUFFER", Informational, "( session_id [, request_id] )", Loc.Instance["L_Displays_the_current_output_buffer_in_hexa_22e017ae"]),
            C("OPENTRAN", Informational, "[ ( database ) ] [WITH options]", Loc.Instance["L_Displays_information_about_the_oldest_acti_114f7a4d"]),
            C("SHOW_STATISTICS", Informational, "( 'table | view' [, target] ) [WITH options]",
                Loc.Instance["L_Displays_current_query_optimization_statis_e53580f4"]),
            C("SQLPERF", Informational, "( LOGSPACE | 'sys.dm_os_latch_stats', CLEAR )", Loc.Instance["L_Provides_transaction_log_space_statistics_3e90950e"]),
            C("TRACESTATUS", Informational, "[ ( trace# [, ...n] ) ] [WITH NO_INFOMSGS]",
                Loc.Instance["L_Displays_the_status_of_trace_flags_which_a_cd3ad3c3"]),
            C("USEROPTIONS", Informational, "", Loc.Instance["L_Returns_the_SET_options_active_for_the_cur_8a517978"]),
            C("PROCCACHE", Informational, "", Loc.Instance["L_Displays_information_about_the_procedure_p_e038e751"]),

            // --- Miscellaneous ---
            C("CLONEDATABASE", Misc, "( source_database, target_database ) [WITH options]",
                Loc.Instance["L_Creates_a_schema_only_read_only_clone_of_a_df379875"]),
            C("FLUSHAUTHCACHE", Misc, "[WITH NO_INFOMSGS]", Loc.Instance["L_Empties_the_database_authentication_cache_b02ae462"]),
            C("HELP", Misc, "( 'command' | '?' )", Loc.Instance["L_Returns_syntax_information_for_the_specifi_4557d2c6"]),
            C("TRACEON", Misc, "( trace# [, ...n] [, -1] ) [WITH NO_INFOMSGS]", Loc.Instance["L_Enables_the_specified_trace_flags_session_d4b7fcc3"]),
            C("TRACEOFF", Misc, "( trace# [, ...n] [, -1] ) [WITH NO_INFOMSGS]", Loc.Instance["L_Disables_the_specified_trace_flags_4c1d0f38"]),

            // --- Undocumented but commonly used in diagnostics ---
            C("PAGE", Undocumented, "( { database | dbid }, file#, page#, print_option )",
                Loc.Instance["L_Dumps_the_contents_of_a_data_index_page_un_b2a6824c"]),
            C("IND", Undocumented, "( { database | dbid }, table, index_id )", Loc.Instance["L_Lists_the_pages_belonging_to_a_table_or_in_1804ee9d"]),
            C("LOG", Undocumented, "( database [, output_level] )", Loc.Instance["L_Displays_the_active_transaction_log_record_22f0a74f"]),
            C("LOGINFO", Undocumented, "[ ( database ) ]", Loc.Instance["L_Displays_information_about_the_virtual_log_ce0c29ff"]),
            C("WRITEPAGE", Undocumented, "( { database | dbid }, file#, page#, offset, length, data )",
                Loc.Instance["L_Writes_directly_to_a_page_dangerous_diagno_a6ad0869"]),
        };
    }
}
