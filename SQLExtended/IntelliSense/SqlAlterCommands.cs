using System.Collections.Generic;
using SQLExtended.Localization;

namespace SQLExtended.IntelliSense;

/// <summary>
/// A single ALTER clause for completion — either an alterable object kind (the word(s)
/// that follow ALTER) or a sub-action of ALTER TABLE — with a one-line description.
/// </summary>
internal sealed class AlterClause
{
    public AlterClause(string keyword, string description)
    {
        Keyword = keyword;
        Description = description;
    }

    public string Keyword { get; }
    public string Description { get; }
}

/// <summary>
/// Completion data for the ALTER statement: the object kinds offered after "ALTER ",
/// and the sub-actions offered after "ALTER TABLE [schema.]name ".
/// </summary>
internal static class SqlAlterCommands
{
    /// <summary>Object kinds that can follow ALTER (ALTER TABLE, ALTER PROCEDURE, …).</summary>
    public static IReadOnlyList<AlterClause> Targets { get; } = new List<AlterClause>
    {
        new AlterClause("TABLE", Loc.Instance["L_Modify_a_table_add_alter_drop_columns_cons_97071ecc"]),
        new AlterClause("VIEW", Loc.Instance["L_Modify_the_definition_of_an_existing_view_7919ac1c"]),
        new AlterClause("PROCEDURE", Loc.Instance["L_Modify_the_definition_of_an_existing_store_252f2541"]),
        new AlterClause("PROC", Loc.Instance["L_Modify_the_definition_of_an_existing_store_ba60d06f"]),
        new AlterClause("FUNCTION", Loc.Instance["L_Modify_the_definition_of_an_existing_user_6f6e59eb"]),
        new AlterClause("TRIGGER", Loc.Instance["L_Modify_the_definition_of_an_existing_trigg_0a33dbf2"]),
        new AlterClause("INDEX", Loc.Instance["L_Rebuild_reorganize_disable_or_set_options_88395c22"]),
        new AlterClause("DATABASE", Loc.Instance["L_Change_database_options_files_filegroups_c_b22d683f"]),
        new AlterClause("DATABASE SCOPED CONFIGURATION", Loc.Instance["L_Configure_database_scoped_settings_such_as_c4caf175"]),
        new AlterClause("SCHEMA", Loc.Instance["L_Transfer_a_securable_object_into_the_speci_b5652d43"]),
        new AlterClause("SEQUENCE", Loc.Instance["L_Change_the_properties_of_an_existing_seque_513cd788"]),
        new AlterClause("LOGIN", Loc.Instance["L_Modify_a_SQL_Server_login_password_default_f91b5caf"]),
        new AlterClause("USER", Loc.Instance["L_Modify_a_database_user_default_schema_logi_16a67ea3"]),
        new AlterClause("ROLE", Loc.Instance["L_Add_or_drop_members_of_a_database_role_or_eb2c5b7b"]),
        new AlterClause("SERVER ROLE", Loc.Instance["L_Add_or_drop_members_of_a_server_role_or_re_b759ef6d"]),
        new AlterClause("APPLICATION ROLE", Loc.Instance["L_Change_the_name_password_or_default_schema_ff8b9166"]),
        new AlterClause("AUTHORIZATION", Loc.Instance["L_Change_the_ownership_of_a_securable_ALTER_6fc24c2b"]),
        new AlterClause("FULLTEXT INDEX", Loc.Instance["L_Modify_a_full_text_index_on_a_table_or_ind_e28fa716"]),
        new AlterClause("FULLTEXT CATALOG", Loc.Instance["L_Rebuild_reorganize_or_set_options_on_a_ful_685e268e"]),
        new AlterClause("PARTITION FUNCTION", Loc.Instance["L_Split_or_merge_the_boundary_values_of_a_pa_300eaf9a"]),
        new AlterClause("PARTITION SCHEME", Loc.Instance["L_Add_a_filegroup_to_or_mark_next_used_on_a_919c652f"]),
        new AlterClause("ASSEMBLY", Loc.Instance["L_Modify_a_CLR_assembly_add_files_change_per_240df0bf"]),
        new AlterClause("QUEUE", Loc.Instance["L_Change_the_properties_of_a_Service_Broker_b6b19287"]),
        new AlterClause("SERVICE", Loc.Instance["L_Change_the_contracts_or_queue_of_a_Service_fb824c0f"]),
        new AlterClause("RESOURCE GOVERNOR", Loc.Instance["L_Reconfigure_disable_or_reset_statistics_fo_999f5b83"]),
        new AlterClause("AVAILABILITY GROUP", Loc.Instance["L_Modify_an_Always_On_availability_group_656f3378"]),
        new AlterClause("SERVER CONFIGURATION", Loc.Instance["L_Change_instance_level_settings_such_as_pro_bb39e7ab"]),
    };

    /// <summary>Sub-actions that can follow "ALTER TABLE [schema.]name ".</summary>
    public static IReadOnlyList<AlterClause> TableActions { get; } = new List<AlterClause>
    {
        new AlterClause("ADD", Loc.Instance["L_Add_a_new_column_or_table_level_constraint_d21ba561"]),
        new AlterClause("ALTER COLUMN", Loc.Instance["L_Change_the_data_type_nullability_or_collat_a3c015a2"]),
        new AlterClause("DROP COLUMN", Loc.Instance["L_Remove_one_or_more_columns_from_the_table_70d0cafe"]),
        new AlterClause("DROP CONSTRAINT", Loc.Instance["L_Remove_a_named_constraint_from_the_table_a507fdae"]),
        new AlterClause("ADD CONSTRAINT", Loc.Instance["L_Add_a_named_PRIMARY_KEY_FOREIGN_KEY_UNIQUE_209b6219"]),
        new AlterClause("WITH CHECK ADD", Loc.Instance["L_Add_a_constraint_and_validate_it_against_e_c28f8c63"]),
        new AlterClause("WITH NOCHECK ADD", Loc.Instance["L_Add_a_constraint_without_validating_existi_67fcbc63"]),
        new AlterClause("CHECK CONSTRAINT", Loc.Instance["L_Re_enable_constraint_checking_CHECK_CONSTR_1fac8f31"]),
        new AlterClause("NOCHECK CONSTRAINT", Loc.Instance["L_Disable_constraint_checking_NOCHECK_CONSTR_acf7134d"]),
        new AlterClause("ENABLE TRIGGER", Loc.Instance["L_Enable_one_or_all_triggers_on_the_table_398675c2"]),
        new AlterClause("DISABLE TRIGGER", Loc.Instance["L_Disable_one_or_all_triggers_on_the_table_92ff5e70"]),
        new AlterClause("REBUILD", Loc.Instance["L_Rebuild_the_table_or_its_partitions_e_g_to_5b925628"]),
        new AlterClause("SWITCH PARTITION", Loc.Instance["L_Switch_a_partition_or_the_whole_table_to_f_f8849e81"]),
        new AlterClause("SET", Loc.Instance["L_Set_table_options_such_as_LOCK_ESCALATION_f0982edb"]),
    };

    /// <summary>Sub-actions that can follow "ALTER INDEX {name | ALL} ON object ".</summary>
    public static IReadOnlyList<AlterClause> IndexActions { get; } = new List<AlterClause>
    {
        new AlterClause("REBUILD", Loc.Instance["L_Rebuild_the_index_from_scratch_removing_fr_7c221057"]),
        new AlterClause("REORGANIZE", Loc.Instance["L_Defragment_the_leaf_level_of_the_index_onl_64026b61"]),
        new AlterClause("DISABLE", Loc.Instance["L_Disable_the_index_making_it_unavailable_un_b4f08490"]),
        new AlterClause("SET", Loc.Instance["L_Change_index_options_such_as_ALLOW_ROW_LOC_50ada033"]),
        new AlterClause("RESUME", Loc.Instance["L_Resume_a_paused_resumable_online_index_reb_949c44c5"]),
        new AlterClause("PAUSE", Loc.Instance["L_Pause_an_in_progress_resumable_online_inde_b4919f54"]),
        new AlterClause("ABORT", Loc.Instance["L_Abort_an_in_progress_or_paused_resumable_o_f89aca83"]),
    };

    /// <summary>Keyword(s) valid in the index-name slot of ALTER INDEX (i.e. ALL).</summary>
    public static IReadOnlyList<AlterClause> IndexNameHints { get; } = new List<AlterClause>
    {
        new AlterClause("ALL", Loc.Instance["L_Apply_the_operation_to_all_indexes_defined_cdab0ab1"]),
    };
}
