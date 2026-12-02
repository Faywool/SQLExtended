using System.Collections.Generic;
using SQLExtended.Localization;

namespace SQLExtended.IntelliSense;

/// <summary>
/// Completion data for hints: the query hints offered inside "OPTION (", the hint names offered inside
/// "USE HINT (", and the table hints offered inside a table reference's "WITH (". Azure Synapse / PDW-only hints (LABEL, FORCE EXTERNALPUSHDOWN, …) are left
/// out: they fail on every box and Azure SQL Database instance this runs against.
/// </summary>
internal static class SqlQueryHints
{
    /// <summary>Query hints that can appear in OPTION ( … ). Reuses <see cref="AlterClause"/> as a plain keyword + description.</summary>
    public static IReadOnlyList<AlterClause> Hints { get; } = new List<AlterClause>
    {
        new AlterClause("RECOMPILE", Loc.Instance["L_Compile_a_fresh_plan_for_this_execution_an_a5c53651"]),
        new AlterClause("MAXDOP", Loc.Instance["L_MAXDOP_n_cap_the_degree_of_parallelism_for_07d85c25"]),
        new AlterClause("OPTIMIZE FOR UNKNOWN", Loc.Instance["L_Optimize_using_average_density_for_every_p_8c243f32"]),
        new AlterClause("OPTIMIZE FOR", Loc.Instance["L_OPTIMIZE_FOR_p_value_UNKNOWN_optimize_for_d6031d37"]),
        new AlterClause("USE HINT", Loc.Instance["L_USE_HINT_name_apply_named_optimizer_behavi_3c37f2dd"]),
        new AlterClause("MAXRECURSION", Loc.Instance["L_MAXRECURSION_n_maximum_recursion_depth_of_00c4abda"]),
        new AlterClause("FAST", Loc.Instance["L_FAST_n_optimize_for_returning_the_first_n_7400ed58"]),
        new AlterClause("FORCE ORDER", Loc.Instance["L_Join_tables_in_the_order_they_are_written_d60d9df1"]),
        new AlterClause("LOOP JOIN", Loc.Instance["L_Use_nested_loops_for_every_join_in_the_que_cd2c2f65"]),
        new AlterClause("HASH JOIN", Loc.Instance["L_Use_hash_joins_for_every_join_in_the_query_c14b1d60"]),
        new AlterClause("MERGE JOIN", Loc.Instance["L_Use_merge_joins_for_every_join_in_the_quer_571afa62"]),
        new AlterClause("HASH GROUP", Loc.Instance["L_Perform_GROUP_BY_DISTINCT_aggregations_by_0204ddfa"]),
        new AlterClause("ORDER GROUP", Loc.Instance["L_Perform_GROUP_BY_DISTINCT_aggregations_by_34bc535c"]),
        new AlterClause("CONCAT UNION", Loc.Instance["L_Perform_UNION_operations_by_concatenation_5c99e5b5"]),
        new AlterClause("HASH UNION", Loc.Instance["L_Perform_UNION_operations_by_hashing_59b5e31a"]),
        new AlterClause("MERGE UNION", Loc.Instance["L_Perform_UNION_operations_by_merging_5395cf2d"]),
        new AlterClause("EXPAND VIEWS", Loc.Instance["L_Expand_indexed_views_into_their_definition_c4d01f68"]),
        new AlterClause("KEEP PLAN", Loc.Instance["L_Relax_the_recompile_threshold_for_temporar_6d9d518d"]),
        new AlterClause("KEEPFIXED PLAN", Loc.Instance["L_Never_recompile_because_of_statistics_chan_fe8fb4ff"]),
        new AlterClause("ROBUST PLAN", Loc.Instance["L_Choose_a_plan_that_works_for_the_maximum_p_0ce4b5c5"]),
        new AlterClause("MAX_GRANT_PERCENT", Loc.Instance["L_MAX_GRANT_PERCENT_n_cap_the_memory_grant_a_ab9579b8"]),
        new AlterClause("MIN_GRANT_PERCENT", Loc.Instance["L_MIN_GRANT_PERCENT_n_guarantee_a_minimum_me_e814c5b2"]),
        new AlterClause("NO_PERFORMANCE_SPOOL", Loc.Instance["L_Prevent_spool_operators_from_being_added_t_1376a02e"]),
        new AlterClause("IGNORE_NONCLUSTERED_COLUMNSTORE_INDEX", Loc.Instance["L_Do_not_use_nonclustered_columnstore_indexe_82897c59"]),
        new AlterClause("PARAMETERIZATION SIMPLE", Loc.Instance["L_Use_simple_parameterization_for_this_query_e4f1fa11"]),
        new AlterClause("PARAMETERIZATION FORCED", Loc.Instance["L_Use_forced_parameterization_for_this_query_7f41599b"]),
        new AlterClause("QUERYTRACEON", Loc.Instance["L_QUERYTRACEON_n_enable_a_plan_affecting_tra_8b9648a5"]),
        new AlterClause("USE PLAN", Loc.Instance["L_USE_PLAN_N_xml_plan_force_the_query_to_use_591ed72a"]),
        new AlterClause("TABLE HINT", Loc.Instance["L_TABLE_HINT_object_hint_apply_a_table_hint_762857be"]),
    };

    /// <summary>Table hints valid inside a table reference's WITH ( … ), and after the object in OPTION (TABLE HINT (object, …)).</summary>
    public static IReadOnlyList<AlterClause> TableHints { get; } = new List<AlterClause>
    {
        new AlterClause("NOLOCK", Loc.Instance["L_Read_without_shared_locks_dirty_reads_are_1ad06926"]),
        new AlterClause("READUNCOMMITTED", Loc.Instance["L_Read_without_shared_locks_dirty_reads_are_89339fa6"]),
        new AlterClause("READCOMMITTED", Loc.Instance["L_Read_committed_isolation_for_this_table_ro_64a9450c"]),
        new AlterClause("READCOMMITTEDLOCK", Loc.Instance["L_Read_committed_using_locking_even_when_REA_f80ca7b8"]),
        new AlterClause("REPEATABLEREAD", Loc.Instance["L_Hold_shared_locks_until_the_end_of_the_tra_cb6aa9b5"]),
        new AlterClause("SERIALIZABLE", Loc.Instance["L_Hold_range_locks_until_the_end_of_the_tran_19effc03"]),
        new AlterClause("HOLDLOCK", Loc.Instance["L_Hold_shared_locks_until_the_end_of_the_tra_d8605084"]),
        new AlterClause("SNAPSHOT", Loc.Instance["L_Snapshot_isolation_for_this_table_memory_o_a9edf0be"]),
        new AlterClause("UPDLOCK", Loc.Instance["L_Take_update_locks_instead_of_shared_locks_e9a47d87"]),
        new AlterClause("XLOCK", Loc.Instance["L_Take_exclusive_locks_held_to_the_end_of_th_51dfed4a"]),
        new AlterClause("ROWLOCK", Loc.Instance["L_Take_row_locks_where_page_or_table_locks_w_046798df"]),
        new AlterClause("PAGLOCK", Loc.Instance["L_Take_page_locks_where_row_or_table_locks_w_0f10ab24"]),
        new AlterClause("TABLOCK", Loc.Instance["L_Take_a_shared_lock_on_the_whole_table_enab_118d7faa"]),
        new AlterClause("TABLOCKX", Loc.Instance["L_Take_an_exclusive_lock_on_the_whole_table_9c5d9cee"]),
        new AlterClause("READPAST", Loc.Instance["L_Skip_rows_locked_by_other_transactions_ins_6851d826"]),
        new AlterClause("NOWAIT", Loc.Instance["L_Fail_immediately_with_an_error_instead_of_335114bf"]),
        new AlterClause("INDEX", Loc.Instance["L_INDEX_name_id_force_the_optimizer_to_use_t_4769d85a"]),
        new AlterClause("FORCESEEK", Loc.Instance["L_Use_only_an_index_seek_to_access_the_table_fa233d5e"]),
        new AlterClause("FORCESCAN", Loc.Instance["L_Use_only_a_scan_to_access_the_table_4cf11c87"]),
        new AlterClause("NOEXPAND", Loc.Instance["L_Use_the_indexed_view_s_index_instead_of_ex_f10ee5d7"]),
        new AlterClause("SPATIAL_WINDOW_MAX_CELLS", Loc.Instance["L_SPATIAL_WINDOW_MAX_CELLS_n_the_maximum_cel_1d5f7cbb"]),
        new AlterClause("KEEPIDENTITY", Loc.Instance["L_INSERT_SELECT_FROM_OPENROWSET_BULK_keep_th_c55ea759"]),
        new AlterClause("KEEPDEFAULTS", Loc.Instance["L_INSERT_SELECT_FROM_OPENROWSET_BULK_insert_da8d3b70"]),
        new AlterClause("IGNORE_CONSTRAINTS", Loc.Instance["L_INSERT_SELECT_FROM_OPENROWSET_BULK_do_not_72ee2c3d"]),
        new AlterClause("IGNORE_TRIGGERS", Loc.Instance["L_INSERT_SELECT_FROM_OPENROWSET_BULK_do_not_18316331"]),
    };

    /// <summary>Names valid inside USE HINT ( '…' ). Inserted as quoted string literals.</summary>
    public static IReadOnlyList<AlterClause> UseHintNames { get; } = new List<AlterClause>
    {
        new AlterClause("ENABLE_QUERY_OPTIMIZER_HOTFIXES", Loc.Instance["L_Enable_query_optimizer_hotfixes_trace_flag_8fe8d4b7"]),
        new AlterClause("DISABLE_PARAMETER_SNIFFING", Loc.Instance["L_Optimize_with_average_data_distribution_ig_e0135d41"]),
        new AlterClause("DISABLE_OPTIMIZER_ROWGOAL", Loc.Instance["L_Disable_row_goal_adjustments_for_TOP_OPTIO_8121d624"]),
        new AlterClause("FORCE_LEGACY_CARDINALITY_ESTIMATION", Loc.Instance["L_Use_the_SQL_Server_2012_and_earlier_cardin_c48bf27b"]),
        new AlterClause("FORCE_DEFAULT_CARDINALITY_ESTIMATION", Loc.Instance["L_Use_the_cardinality_estimator_matching_the_4a6ec589"]),
        new AlterClause("ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES", Loc.Instance["L_Assume_minimum_selectivity_full_correlatio_066ef060"]),
        new AlterClause("ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES", Loc.Instance["L_Assume_full_independence_when_estimating_A_15757add"]),
        new AlterClause("ASSUME_PARTIAL_CORRELATION_FOR_FILTER_ESTIMATES", Loc.Instance["L_Assume_partial_correlation_exponential_bac_c980b2e7"]),
        new AlterClause("ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS", Loc.Instance["L_Use_simple_containment_instead_of_base_con_6556bf90"]),
        new AlterClause("ENABLE_HIST_AMENDMENT_FOR_ASC_KEYS", Loc.Instance["L_Enable_automatic_histogram_amendment_for_a_9e0a9b19"]),
        new AlterClause("DISABLE_OPTIMIZED_NESTED_LOOP", Loc.Instance["L_Do_not_sort_rows_before_a_nested_loops_joi_c953e9b1"]),
        new AlterClause("DISABLE_BATCH_MODE_ADAPTIVE_JOINS", Loc.Instance["L_Disable_batch_mode_adaptive_joins_9ee129d3"]),
        new AlterClause("DISABLE_BATCH_MODE_MEMORY_GRANT_FEEDBACK", Loc.Instance["L_Disable_batch_mode_memory_grant_feedback_48667c90"]),
        new AlterClause("DISABLE_ROW_MODE_MEMORY_GRANT_FEEDBACK", Loc.Instance["L_Disable_row_mode_memory_grant_feedback_c699e231"]),
        new AlterClause("DISABLE_INTERLEAVED_EXECUTION_TVF", Loc.Instance["L_Disable_interleaved_execution_for_multi_st_b41d0520"]),
        new AlterClause("DISABLE_DEFERRED_COMPILATION_TV", Loc.Instance["L_Disable_table_variable_deferred_compilatio_f2cd06dd"]),
        new AlterClause("DISABLE_TSQL_SCALAR_UDF_INLINING", Loc.Instance["L_Disable_scalar_UDF_inlining_f7a4220b"]),
        new AlterClause("DISALLOW_BATCH_MODE", Loc.Instance["L_Disable_batch_mode_execution_for_this_quer_fc339050"]),
        new AlterClause("DISABLE_PARAMETER_SENSITIVE_PLAN_OPTIMIZATION", Loc.Instance["L_Disable_parameter_sensitive_plan_optimizat_13f1be1d"]),
        new AlterClause("QUERY_PLAN_PROFILE", Loc.Instance["L_Enable_lightweight_profiling_for_this_quer_f0949a7c"]),
        new AlterClause("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_100", Loc.Instance["L_Optimize_as_under_compatibility_level_100_ed27173e"]),
        new AlterClause("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110", Loc.Instance["L_Optimize_as_under_compatibility_level_110_2ad82a15"]),
        new AlterClause("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120", Loc.Instance["L_Optimize_as_under_compatibility_level_120_84f05044"]),
        new AlterClause("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_130", Loc.Instance["L_Optimize_as_under_compatibility_level_130_be1721f0"]),
        new AlterClause("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140", Loc.Instance["L_Optimize_as_under_compatibility_level_140_dcc4821d"]),
        new AlterClause("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150", Loc.Instance["L_Optimize_as_under_compatibility_level_150_82cc49c2"]),
        new AlterClause("QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160", Loc.Instance["L_Optimize_as_under_compatibility_level_160_60bd8fea"]),
    };
}
