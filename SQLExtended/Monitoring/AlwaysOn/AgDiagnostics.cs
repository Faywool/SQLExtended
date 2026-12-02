using SQLExtended.Localization;
using System;
using System.Collections.Generic;
using System.Linq;

namespace SQLExtended.Monitoring.AlwaysOn;

/// <summary>
/// The thresholds the diagnostic rules judge against. Defaults are deliberately conservative — a rule that
/// fires on a healthy production system trains people to ignore the tab.
/// </summary>
internal sealed class AgThresholds
{
    /// <summary>Estimated data loss (send queue ÷ send rate) that counts as degraded, then as broken.</summary>
    public double RpoWarningSeconds { get; set; } = 60d;
    public double RpoCriticalSeconds { get; set; } = 300d;

    /// <summary>secondary_lag_seconds above this is a warning. Only meaningful where the column exists.</summary>
    public double SecondaryLagWarningSeconds { get; set; } = 60d;

    /// <summary>Queue sizes, in KB, above which a queue is called out on its own rather than only via the RPO estimate.</summary>
    public long SendQueueWarningKb { get; set; } = 100_000L;
    public long RedoQueueWarningKb { get; set; } = 100_000L;

    /// <summary>Added commit latency per transaction, in milliseconds, before synchronous commit is called expensive.</summary>
    public double CommitDelayWarningMs { get; set; } = 20d;
}

/// <summary>
/// Turns a collected <see cref="AgSnapshot"/> into a ranked list of findings.
///
/// This exists because the grids show state and state is not the same as a verdict. The worst Always On
/// conditions are combinations no single grid reveals: an automatic-failover pair whose secondary is merely
/// SYNCHRONIZING reads as healthy on both the Replicas and Databases tabs, and means the cluster cannot fail
/// over right now. A group whose synchronized secondary count has dropped below
/// required_synchronized_secondaries_to_commit is about to start refusing commits on the primary, and nothing
/// in any DMV column says so in words.
///
/// Two rules govern every check here:
///  * NULL is never a finding. Several *_state_desc columns are populated only for replicas local to the queried
///    instance, so from a secondary the primary's operational state is NULL — that means "not visible from
///    here", and firing on it would put a critical row against a perfectly healthy primary on every poll.
///  * SYNCHRONOUS_COMMIT is what makes SYNCHRONIZING interesting. On an asynchronous replica it is the normal
///    steady state, and flagging it would bury the real findings.
///
/// Pure and side-effect free apart from filling <see cref="AgSnapshot.Issues"/>, which also makes it the one
/// piece of the dashboard that could be unit tested without a server.
/// </summary>
internal static class AgDiagnostics
{
    public static void Evaluate(AgSnapshot snapshot, AgCapabilities caps, AgThresholds thresholds)
    {
        if (snapshot == null || !snapshot.IsAvailable) return;
        thresholds = thresholds ?? new AgThresholds();

        var issues = snapshot.Issues;
        issues.Clear();

        CheckCluster(snapshot, issues);
        CheckReplicas(snapshot, issues);
        CheckClusterNodes(snapshot, issues);
        CheckDatabases(snapshot, thresholds, issues);
        CheckFailoverReadiness(snapshot, issues);
        CheckCommitQuorum(snapshot, caps, issues);
        CheckListeners(snapshot, issues);
        CheckRouting(snapshot, issues);
        CheckSeeding(snapshot, issues);
        CheckThroughput(snapshot, thresholds, issues);
        CheckConfiguration(snapshot, caps, issues);

        // Worst first, then by area so repeated findings of a kind stay together.
        issues.Sort((a, b) =>
        {
            int bySeverity = a.Severity.CompareTo(b.Severity);
            if (bySeverity != 0) return bySeverity;
            int byArea = string.Compare(a.Area, b.Area, StringComparison.OrdinalIgnoreCase);
            return byArea != 0 ? byArea : string.Compare(a.Subject, b.Subject, StringComparison.OrdinalIgnoreCase);
        });

        AddAllClear(snapshot, issues);
    }

    private static void Add(List<AgIssueRow> issues, AgIssueSeverity severity, string area, string subject, string detail, string recommendation) =>
        issues.Add(new AgIssueRow { Severity = severity, Area = area, Subject = subject, Detail = detail, Recommendation = recommendation });

    // -------------------------------------------------------------------------------------------------
    // Cluster and quorum
    // -------------------------------------------------------------------------------------------------

    private static void CheckCluster(AgSnapshot snapshot, List<AgIssueRow> issues)
    {
        var cluster = snapshot.Cluster;
        if (cluster != null && !string.IsNullOrWhiteSpace(cluster.QuorumState) && !cluster.IsQuorumHealthy)
        {
            string quorumType = cluster.QuorumType ?? Loc.Instance["L_unknown_50d8b4a9"];
            Add(issues, AgIssueSeverity.Critical, "Cluster", cluster.ClusterName ?? Loc.Instance["L_cluster_20933b0a"],
                Loc.Instance.Format("L_Quorum_state_is_0_quorum_type_1_f91ff3f7", cluster.QuorumState, quorumType),
                Loc.Instance["L_Every_group_on_this_cluster_goes_offline_i_44ed6d2e"]);
        }

        foreach (var member in snapshot.ClusterMembers)
        {
            if (!member.IsUnhealthy) continue;

            bool votes = member.QuorumVotes.GetValueOrDefault() > 0;
            Add(issues, votes ? AgIssueSeverity.Critical : AgIssueSeverity.Warning, "Cluster", member.MemberName,
                Loc.Instance.Format("L_Cluster_member_is_0_and_holds_1_quorum_vot_a6a785d2", member.MemberState, member.QuorumVotes.GetValueOrDefault()),
                votes
                    ? Loc.Instance["L_A_voting_member_that_is_down_brings_the_cl_4f614447"]
                    : Loc.Instance["L_The_member_is_down_but_holds_no_vote_so_qu_4e73fff2"]);
        }
    }

    private static void CheckClusterNodes(AgSnapshot snapshot, List<AgIssueRow> issues)
    {
        foreach (var node in snapshot.ClusterNodes)
        {
            string subject = $"{node.AgName} / {node.ReplicaServerName}";

            if (node.IsUnhealthy)
            {
                Add(issues, AgIssueSeverity.Critical, "Cluster", subject,
                    Loc.Instance.Format("L_Replica_is_NOT_JOINED_to_the_cluster_group_3f9c0cd0", node.NodeName),
                    Loc.Instance["L_The_replica_is_configured_but_is_not_parti_18e26bce"]);
            }
            else if (node.IsWarning)
            {
                Add(issues, AgIssueSeverity.Warning, "Cluster", subject,
                    Loc.Instance.Format("L_Join_state_is_0_node_1_f135a167", node.JoinState, node.NodeName),
                    Loc.Instance["L_The_replica_is_joined_but_cannot_take_part_83b44608"]);
            }
        }
    }

    // -------------------------------------------------------------------------------------------------
    // Replicas
    // -------------------------------------------------------------------------------------------------

    private static void CheckReplicas(AgSnapshot snapshot, List<AgIssueRow> issues)
    {
        foreach (var group in snapshot.Groups)
        {
            // No primary at all: every replica is RESOLVING. Clients cannot connect to the group.
            bool anyPrimary = snapshot.Replicas.Any(r => string.Equals(r.AgName, group.Name, StringComparison.OrdinalIgnoreCase)
                                                      && AgReplicaRow.IsState(r.Role, "PRIMARY"));
            bool anyRoleKnown = snapshot.Replicas.Any(r => string.Equals(r.AgName, group.Name, StringComparison.OrdinalIgnoreCase)
                                                        && !string.IsNullOrWhiteSpace(r.Role));

            if (anyRoleKnown && !anyPrimary && string.IsNullOrEmpty(group.PrimaryReplica))
            {
                Add(issues, AgIssueSeverity.Critical, "Replica", group.Name,
                    Loc.Instance["L_The_group_has_no_primary_replica_every_rep_30bf9eb9"],
                    Loc.Instance["L_The_group_is_offline_to_clients_This_norma_eb3574a7"]);
            }
        }

        foreach (var replica in snapshot.Replicas)
        {
            string subject = $"{replica.AgName} / {replica.ReplicaServerName}";

            if (AgReplicaRow.IsBadState(replica.ConnectedState, "CONNECTED"))
            {
                string detail = string.IsNullOrWhiteSpace(replica.LastConnectErrorDescription)
                    ? Loc.Instance.Format("L_Replica_is_0_3141ee5d", replica.ConnectedState)
                    : Loc.Instance.Format("L_Replica_is_0_Last_connect_error_1_51f39e37", replica.ConnectedState, replica.LastConnectErrorDescription.Trim());
                string endpoint = replica.EndpointUrl ?? Loc.Instance["L_endpoint_url_not_reported_9b45375b"];

                Add(issues, AgIssueSeverity.Critical, "Replica", subject, detail,
                    Loc.Instance.Format("L_Nothing_is_being_sent_to_this_replica_so_i_6cab5490", endpoint));
            }

            if (AgReplicaRow.IsState(replica.SynchronizationHealth, "NOT_HEALTHY"))
            {
                Add(issues, AgIssueSeverity.Critical, "Replica", subject,
                    Loc.Instance["L_Synchronization_health_is_NOT_HEALTHY_41c8e5c7"],
                    Loc.Instance["L_At_least_one_database_on_this_replica_is_n_bc4b2ea5"]);
            }
            else if (AgReplicaRow.IsState(replica.SynchronizationHealth, "PARTIALLY_HEALTHY"))
            {
                Add(issues, AgIssueSeverity.Warning, "Replica", subject,
                    Loc.Instance["L_Synchronization_health_is_PARTIALLY_HEALTH_b6dd1fbe"],
                    Loc.Instance["L_Some_databases_are_behind_their_target_syn_fa96598d"]);
            }

            if (AgReplicaRow.IsState(replica.OperationalState, "FAILED", "FAILED_NO_QUORUM"))
            {
                Add(issues, AgIssueSeverity.Critical, "Replica", subject,
                    Loc.Instance.Format("L_Operational_state_is_0_bef78e2f", replica.OperationalState),
                    Loc.Instance["L_The_replica_has_failed_rather_than_being_m_22a16ea7"]);
            }
            else if (AgReplicaRow.IsState(replica.OperationalState, "PENDING", "PENDING_FAILOVER", "ONLINE_IN_PROGRESS"))
            {
                Add(issues, AgIssueSeverity.Warning, "Replica", subject,
                    Loc.Instance.Format("L_Operational_state_is_0_the_replica_is_mid_2803cc3d", replica.OperationalState),
                    Loc.Instance["L_Transitional_on_its_own_If_it_stays_here_a_54a31e65"]);
            }

            if (AgReplicaRow.IsBadState(replica.RecoveryHealth, "ONLINE"))
            {
                Add(issues, AgIssueSeverity.Warning, "Replica", subject,
                    Loc.Instance.Format("L_Recovery_health_is_0_4fe9aff9", replica.RecoveryHealth),
                    Loc.Instance["L_One_or_more_databases_on_the_replica_are_n_11314fec"]);
            }
        }
    }

    // -------------------------------------------------------------------------------------------------
    // Databases
    // -------------------------------------------------------------------------------------------------

    private static void CheckDatabases(AgSnapshot snapshot, AgThresholds thresholds, List<AgIssueRow> issues)
    {
        foreach (var db in snapshot.Databases)
        {
            string subject = Loc.Instance.Format("L_0_1_on_2_a5ac9b12", db.AgName, db.DatabaseName, db.ReplicaServerName);
            bool isSynchronous = AgReplicaRow.IsState(db.AvailabilityMode, "SYNCHRONOUS_COMMIT");

            if (db.IsSuspended == true)
            {
                string detail = string.IsNullOrWhiteSpace(db.SuspendReason)
                    ? Loc.Instance["L_Data_movement_is_suspended_5e717809"]
                    : Loc.Instance.Format("L_Data_movement_is_suspended_0_fb0cf88d", db.SuspendReason);
                Add(issues, AgIssueSeverity.Critical, "Database", subject, detail,
                    Loc.Instance["L_Nothing_is_being_sent_or_redone_for_this_d_abf8153d"]);
            }

            if (db.IsDatabaseJoined == false)
            {
                Add(issues, AgIssueSeverity.Warning, "Database", subject,
                    Loc.Instance["L_The_database_is_in_the_availability_group_71199983"],
                    Loc.Instance["L_It_is_not_being_protected_here_at_all_Join_d6f36738"]);
            }

            if (AgReplicaRow.IsState(db.SynchronizationState, "NOT_SYNCHRONIZING"))
            {
                Add(issues, AgIssueSeverity.Critical, "Database", subject,
                    Loc.Instance["L_Synchronization_state_is_NOT_SYNCHRONIZING_6ef572b4"],
                    Loc.Instance["L_The_database_is_not_receiving_log_Check_th_e7967a73"]);
            }
            else if (isSynchronous && AgReplicaRow.IsState(db.SynchronizationState, "SYNCHRONIZING") && !db.IsPrimaryReplica)
            {
                Add(issues, AgIssueSeverity.Warning, "Database", subject,
                    Loc.Instance["L_A_synchronous_commit_secondary_is_SYNCHRON_b62862d6"],
                    Loc.Instance["L_Until_it_catches_up_there_is_no_zero_data_25115579"]);
            }

            if (AgReplicaRow.IsBadState(db.DatabaseState, "ONLINE"))
            {
                Add(issues, AgIssueSeverity.Critical, "Database", subject,
                    Loc.Instance.Format("L_Database_state_is_0_f879e32d", db.DatabaseState),
                    Loc.Instance["L_The_database_itself_is_not_online_on_this_5bb5b34d"]);
            }

            // RPO. Est. data loss is the send queue drained at the current send rate — what an unplanned
            // failover would lose right now.
            double? rpo = db.EstimatedDataLossSeconds;
            if (rpo != null && !db.IsPrimaryReplica)
            {
                if (rpo > thresholds.RpoCriticalSeconds)
                {
                    Add(issues, AgIssueSeverity.Critical, "Data loss", subject,
                        Loc.Instance.Format("L_Estimated_data_loss_is_0_1_of_send_queue_a_3162030f", Describe(rpo.Value), FormatKb(db.LogSendQueueKb), FormatKb(db.LogSendRateKbSec)),
                        Loc.Instance.Format("L_Past_the_0_threshold_Failing_over_now_woul_0d51890e", Describe(thresholds.RpoCriticalSeconds)));
                }
                else if (rpo > thresholds.RpoWarningSeconds)
                {
                    Add(issues, AgIssueSeverity.Warning, "Data loss", subject,
                        Loc.Instance.Format("L_Estimated_data_loss_is_0_547195ee", Describe(rpo.Value)),
                        Loc.Instance.Format("L_Above_the_0_warning_threshold_but_still_mo_6d6fc156", Describe(thresholds.RpoWarningSeconds)));
                }
            }

            if (db.SecondaryLagSeconds.GetValueOrDefault() > thresholds.SecondaryLagWarningSeconds && !db.IsPrimaryReplica)
            {
                Add(issues, AgIssueSeverity.Warning, "Data loss", subject,
                    Loc.Instance.Format("L_Secondary_lag_is_0_behind_the_primary_43ea3822", Describe(db.SecondaryLagSeconds.Value)),
                    Loc.Instance["L_This_is_the_server_s_own_measure_of_how_fa_d54a6e0a"]);
            }

            // A queue that is not draining. Rate zero with a non-empty queue is the interesting shape — a big
            // queue that is moving fast is a busy system, not a broken one.
            if (db.LogSendQueueKb.GetValueOrDefault() > thresholds.SendQueueWarningKb && db.LogSendRateKbSec.GetValueOrDefault() <= 0 && !db.IsPrimaryReplica)
            {
                Add(issues, AgIssueSeverity.Warning, "Queue", subject,
                    Loc.Instance.Format("L_Send_queue_is_0_and_the_send_rate_is_zero_6d45ca7b", FormatKb(db.LogSendQueueKb)),
                    Loc.Instance["L_Log_is_queued_on_the_primary_and_nothing_i_ce5edb3b"]);
            }

            if (db.RedoQueueKb.GetValueOrDefault() > thresholds.RedoQueueWarningKb && db.RedoRateKbSec.GetValueOrDefault() <= 0 && !db.IsPrimaryReplica)
            {
                Add(issues, AgIssueSeverity.Warning, "Queue", subject,
                    Loc.Instance.Format("L_Redo_queue_is_0_and_the_redo_rate_is_zero_18b1424a", FormatKb(db.RedoQueueKb)),
                    Loc.Instance["L_Log_has_arrived_but_is_not_being_applied_T_d7d1344e"]);
            }
            else if (db.RedoQueueKb.GetValueOrDefault() > thresholds.RedoQueueWarningKb && !db.IsPrimaryReplica)
            {
                Add(issues, AgIssueSeverity.Warning, "Queue", subject,
                    Loc.Instance.Format("L_Redo_queue_is_0_draining_at_1_s_2_to_catch_7e836bf0", FormatKb(db.RedoQueueKb), FormatKb(db.RedoRateKbSec), Describe(db.EstimatedRecoverySeconds)),
                    Loc.Instance["L_The_data_is_safe_it_has_been_hardened_here_57ec04d6"]);
            }
        }
    }

    /// <summary>
    /// Whether each group could actually fail over automatically at this instant.
    ///
    /// This is the check that cannot be made from any single grid: it needs the replica's failover mode and
    /// availability mode, plus every one of its databases' synchronization state and failover readiness, at once.
    /// </summary>
    private static void CheckFailoverReadiness(AgSnapshot snapshot, List<AgIssueRow> issues)
    {
        foreach (var group in snapshot.Groups)
        {
            var autoSecondaries = snapshot.Replicas
                .Where(r => string.Equals(r.AgName, group.Name, StringComparison.OrdinalIgnoreCase)
                         && AgReplicaRow.IsState(r.FailoverMode, "AUTOMATIC")
                         && AgReplicaRow.IsState(r.AvailabilityMode, "SYNCHRONOUS_COMMIT")
                         && !AgReplicaRow.IsState(r.Role, "PRIMARY"))
                .ToList();

            if (autoSecondaries.Count == 0) continue;

            var ready = new List<string>();
            var notReady = new List<string>();

            foreach (var replica in autoSecondaries)
            {
                var databases = snapshot.Databases
                    .Where(d => string.Equals(d.AgName, group.Name, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(d.ReplicaServerName, replica.ReplicaServerName, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                // No database rows for a replica means this vantage point cannot see them (we are on a
                // secondary), not that the replica is unready. Stay silent rather than guess.
                if (databases.Count == 0) continue;

                bool allReady = databases.All(d => AgReplicaRow.IsState(d.SynchronizationState, "SYNCHRONIZED") && d.IsFailoverReady != false);
                (allReady ? ready : notReady).Add(replica.ReplicaServerName);
            }

            if (notReady.Count == 0) continue;

            if (ready.Count == 0)
            {
                Add(issues, AgIssueSeverity.Critical, "Failover", group.Name,
                    Loc.Instance.Format("L_No_automatic_failover_partner_is_ready_0_84798674", string.Join(", ", notReady)),
                    Loc.Instance["L_The_group_is_configured_for_automatic_fail_a8860f23"]);
            }
            else
            {
                Add(issues, AgIssueSeverity.Warning, "Failover", group.Name,
                    Loc.Instance.Format("L_Automatic_failover_is_possible_0_ready_but_25ada0f4", string.Join(", ", ready), string.Join(", ", notReady)),
                    Loc.Instance["L_One_partner_is_still_ready_so_automatic_fa_d0f67bea"]);
            }
        }
    }

    /// <summary>
    /// required_synchronized_secondaries_to_commit: when fewer synchronized secondaries are available than the
    /// group requires, the primary stops accepting commits. This is a total outage that shows up nowhere as a
    /// health state — every replica can read HEALTHY while the application is timing out on every write.
    /// </summary>
    private static void CheckCommitQuorum(AgSnapshot snapshot, AgCapabilities caps, List<AgIssueRow> issues)
    {
        if (caps == null || !caps.HasRequiredSyncSecondaries) return;

        foreach (var group in snapshot.Groups)
        {
            int required = group.RequiredSynchronizedSecondaries.GetValueOrDefault();
            if (required <= 0) continue;

            var syncSecondaries = snapshot.Replicas
                .Where(r => string.Equals(r.AgName, group.Name, StringComparison.OrdinalIgnoreCase)
                         && AgReplicaRow.IsState(r.AvailabilityMode, "SYNCHRONOUS_COMMIT")
                         && !AgReplicaRow.IsState(r.Role, "PRIMARY"))
                .ToList();

            // Count a secondary as available when it is connected and every database row we can see for it is
            // synchronized. Where we cannot see its databases (from another secondary), fall back to its own
            // synchronization health rather than assuming the worst.
            int available = 0;
            foreach (var replica in syncSecondaries)
            {
                if (AgReplicaRow.IsBadState(replica.ConnectedState, "CONNECTED")) continue;

                var databases = snapshot.Databases
                    .Where(d => string.Equals(d.AgName, group.Name, StringComparison.OrdinalIgnoreCase)
                             && string.Equals(d.ReplicaServerName, replica.ReplicaServerName, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                bool synchronized = databases.Count > 0
                    ? databases.All(d => AgReplicaRow.IsState(d.SynchronizationState, "SYNCHRONIZED"))
                    : AgReplicaRow.IsState(replica.SynchronizationHealth, "HEALTHY");

                if (synchronized) available++;
            }

            if (available < required)
            {
                Add(issues, AgIssueSeverity.Critical, "Commit quorum", group.Name,
                    Loc.Instance.Format("L_The_group_requires_0_synchronized_secondar_4978cdee", required, available),
                    Loc.Instance["L_The_primary_refuses_commits_while_this_is_4b1662a1"]);
            }
            else if (available == required)
            {
                Add(issues, AgIssueSeverity.Information, "Commit quorum", group.Name,
                    Loc.Instance.Format("L_Exactly_0_synchronized_secondary_replica_s_1fa5adcb", required),
                    Loc.Instance["L_Working_with_no_margin_losing_one_more_syn_5f7b560b"]);
            }
        }
    }

    // -------------------------------------------------------------------------------------------------
    // Listeners and routing
    // -------------------------------------------------------------------------------------------------

    private static void CheckListeners(AgSnapshot snapshot, List<AgIssueRow> issues)
    {
        foreach (var listener in snapshot.Listeners)
        {
            string subject = $"{listener.AgName} / {listener.DnsName}";

            if (listener.IsUnhealthy)
            {
                Add(issues, AgIssueSeverity.Critical, "Listener", subject,
                    Loc.Instance.Format("L_Listener_IP_0_is_1_52feaa32", listener.IpAddress ?? Loc.Instance["L_unknown_d4bdf564"], listener.StateDescription),
                    Loc.Instance["L_Clients_connecting_through_the_listener_fa_a469ff8c"]);
            }
            else if (listener.IsConformant == false)
            {
                Add(issues, AgIssueSeverity.Warning, "Listener", subject,
                    Loc.Instance["L_The_listener_is_not_conformant_with_the_cl_342a9e11"],
                    Loc.Instance.Format("L_SQL_Server_and_the_cluster_disagree_about_7c3dd23f", listener.IpConfigurationFromCluster ?? Loc.Instance["L_not_reported_4b71ecf8"])
                        + " " + Loc.Instance["L_Recreate_the_listener_from_SQL_Server_rath_b7150764"]);
            }
        }

        foreach (var group in snapshot.Groups)
        {
            bool hasListener = snapshot.Listeners.Any(l => string.Equals(l.AgName, group.Name, StringComparison.OrdinalIgnoreCase));
            if (hasListener) continue;

            // Information, not a warning: a listener is normal but not required, and plenty of groups are
            // reached by node name on purpose. Nothing is broken right now, so it does not earn amber.
            Add(issues, AgIssueSeverity.Information, "Listener", group.Name,
                Loc.Instance["L_The_group_has_no_listener_2491ae1a"],
                Loc.Instance["L_Clients_have_to_connect_to_a_node_name_dir_616f8a06"]);
        }
    }

    private static void CheckRouting(AgSnapshot snapshot, List<AgIssueRow> issues)
    {
        foreach (var route in snapshot.Routing)
        {
            string subject = $"{route.AgName} / {route.SourceReplica} → {route.TargetReplica}";

            if (string.IsNullOrWhiteSpace(route.ReadOnlyRoutingUrl))
            {
                Add(issues, AgIssueSeverity.Warning, "Routing", subject,
                    Loc.Instance.Format("L_Routing_target_0_has_no_read_only_routing_d20efebe", route.TargetReplica),
                    Loc.Instance["L_The_routing_list_looks_configured_but_this_de276f76"]);
            }
            else if (AgReplicaRow.IsState(route.TargetReadableSecondary, "NO"))
            {
                Add(issues, AgIssueSeverity.Warning, "Routing", subject,
                    Loc.Instance.Format("L_Routing_target_0_does_not_allow_read_only_1a2c2c9e", route.TargetReplica),
                    Loc.Instance["L_Read_intent_connections_routed_here_are_re_e135b5cb"]);
            }
        }

        // A readable secondary that no routing list points at: read-intent connections land on the primary
        // instead, silently, and the secondary's whole purpose goes unused.
        foreach (var replica in snapshot.Replicas)
        {
            if (AgReplicaRow.IsState(replica.Role, "PRIMARY")) continue;
            if (!AgReplicaRow.IsState(replica.ReadableSecondary, "ALL", "READ_ONLY")) continue;

            bool isRoutingTarget = snapshot.Routing.Any(r => string.Equals(r.AgName, replica.AgName, StringComparison.OrdinalIgnoreCase)
                                                          && string.Equals(r.TargetReplica, replica.ReplicaServerName, StringComparison.OrdinalIgnoreCase));
            if (isRoutingTarget) continue;

            Add(issues, AgIssueSeverity.Information, "Routing", $"{replica.AgName} / {replica.ReplicaServerName}",
                Loc.Instance["L_Replica_accepts_read_only_connections_but_5905cfae"],
                Loc.Instance["L_ApplicationIntent_ReadOnly_connections_thr_e31abe7b"]);
        }
    }

    // -------------------------------------------------------------------------------------------------
    // Seeding, throughput, configuration
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Seeding findings, from two DMVs that both keep finished work around.
    ///
    /// <c>sys.dm_hadr_automatic_seeding</c> is a <em>history</em> table, not a current-state view: one row per
    /// attempt, kept for the life of the group (it is memory-resident, so only a restart clears it). A seed that
    /// failed once and succeeded on the retry leaves both rows behind, so firing on every failed row reports a
    /// problem that was fixed months ago and goes on reporting it until the instance bounces — which on this tab
    /// is indistinguishable from a database that is unprotected right now, and is exactly how a diagnostics tab
    /// gets ignored.
    ///
    /// So only the newest attempt per database is judged, and even that is demoted to Information once the
    /// database is demonstrably seeded: the attempt itself says COMPLETED, or every secondary reports the database
    /// joined. A warning here has to mean "this database is not on that replica now".
    /// </summary>
    private static void CheckSeeding(AgSnapshot snapshot, List<AgIssueRow> issues)
    {
        foreach (var attempt in LatestSeedAttemptPerDatabase(snapshot.AutoSeeding))
        {
            if (!attempt.IsFailed) continue;

            string subject = $"{attempt.AgName} / {attempt.DatabaseName}";
            string failure = attempt.FailureState ?? Loc.Instance["L_unknown_50d8b4a9"];
            if (attempt.ErrorCode.GetValueOrDefault() != 0) failure = Loc.Instance.Format("L_0_error_1_6990bf94", failure, attempt.ErrorCode);
            string started = attempt.StartTime != null ? Loc.Instance.Format("L_started_0_yyyy_MM_dd_HH_mm_ceb45e9c", attempt.StartTime) : "";

            bool? joined = IsJoinedOnEverySecondary(snapshot, attempt);

            if (attempt.IsCompleted || joined == true)
            {
                Add(issues, AgIssueSeverity.Information, "Seeding", subject,
                    Loc.Instance.Format("L_A_seeding_attempt_failed_0_after_1_attempt_27d4e629", failure, attempt.NumberOfAttempts, started),
                    Loc.Instance["L_Nothing_to_do_this_is_history_not_a_curren_e83bc1d3"]);
                continue;
            }

            string key = joined == null ? "L_The_most_recent_seeding_attempt_failed_0_a_9fd0b7e2" : "L_The_most_recent_seeding_attempt_failed_0_a_3c04b6f9";
            Add(issues, AgIssueSeverity.Warning, "Seeding", subject,
                Loc.Instance.Format(key, failure, attempt.NumberOfAttempts, started),
                Loc.Instance["L_The_database_is_not_seeded_to_that_replica_1c371d71"]);
        }

        // dm_hadr_physical_seeding_stats keeps recent transfers too, and end_time_utc is what separates one still
        // running from one that has finished. A failure message on a finished transfer is the same stale reading as
        // above — the transfer reported a problem, retried, and completed.
        foreach (var seed in snapshot.Seeding.Where(s => !string.IsNullOrWhiteSpace(s.FailureMessage)))
        {
            string subject = $"{seed.LocalDatabaseName} → {seed.RemoteMachineName}";

            if (seed.EndTimeUtc != null)
            {
                Add(issues, AgIssueSeverity.Information, "Seeding", subject,
                    Loc.Instance.Format("L_A_seeding_transfer_that_has_since_finished_bc75da31", seed.FailureMessage.Trim()),
                    Loc.Instance["L_The_transfer_is_no_longer_running_so_this_bbdcd337"]);
                continue;
            }

            Add(issues, AgIssueSeverity.Warning, "Seeding", subject,
                Loc.Instance.Format("L_In_flight_seeding_reported_0_66b013c6", seed.FailureMessage.Trim()),
                Loc.Instance["L_The_transfer_is_still_running_and_has_repo_20dd3e94"]);
        }
    }

    /// <summary>
    /// The newest attempt per (group, database). Rows with no start time sort last — a null cannot be compared, and
    /// letting one win over a stamped row would re-raise a failure the next attempt already fixed.
    /// </summary>
    private static IEnumerable<AgAutoSeedRow> LatestSeedAttemptPerDatabase(IEnumerable<AgAutoSeedRow> attempts) =>
        attempts.GroupBy(a => $"{a.AgName}|{a.DatabaseName}", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(a => a.StartTime ?? DateTime.MinValue).First());

    /// <summary>
    /// Whether the database is joined on every secondary in its group — the evidence that a failed seeding attempt
    /// has since been made good.
    ///
    /// Null when it cannot be told, and an unknown must never silence the finding: sys.dm_hadr_automatic_seeding
    /// names no replica, so with no database rows for the group, or on a release without is_database_joined (the
    /// column is then substituted as NULL), there is nothing to check the attempt against. One secondary explicitly
    /// *not* joined answers false whatever the others say — that replica is the one the attempt could have been for.
    /// </summary>
    private static bool? IsJoinedOnEverySecondary(AgSnapshot snapshot, AgAutoSeedRow attempt)
    {
        var rows = snapshot.Databases.Where(d => !d.IsPrimaryReplica
                                              && string.Equals(d.AgName, attempt.AgName, StringComparison.OrdinalIgnoreCase)
                                              && string.Equals(d.DatabaseName, attempt.DatabaseName, StringComparison.OrdinalIgnoreCase)).ToList();

        if (rows.Count == 0) return null;
        if (rows.Any(d => d.IsDatabaseJoined == false)) return false;
        if (rows.Any(d => d.IsDatabaseJoined == null)) return null;
        return true;
    }

    private static void CheckThroughput(AgSnapshot snapshot, AgThresholds thresholds, List<AgIssueRow> issues)
    {
        foreach (var row in snapshot.Throughput)
        {
            double? delay = row.AvgCommitDelayMs;
            if (delay == null || delay <= thresholds.CommitDelayWarningMs) continue;

            Add(issues, AgIssueSeverity.Warning, "Commit latency", row.DatabaseName,
                Loc.Instance.Format("L_Synchronous_commit_is_adding_about_0_N1_ms_ff1c2683", delay.Value, row.MirroredWriteTransactionsPerSec),
                Loc.Instance.Format("L_Above_the_0_N0_ms_threshold_Every_write_on_50b63b94", thresholds.CommitDelayWarningMs));
        }

        foreach (var row in snapshot.Transport.Where(t => t.IsWarning))
        {
            bool flow = row.FlowControlTimeMsPerSec.GetValueOrDefault() > 0;
            bool resent = row.ResentMessagesPerSec.GetValueOrDefault() > 0;

            string detail = flow && resent
                ? Loc.Instance.Format("L_Transport_is_throttling_0_N0_ms_s_in_flow_4f41d0b6", row.FlowControlTimeMsPerSec, row.ResentMessagesPerSec)
                : flow
                    ? Loc.Instance.Format("L_Transport_is_throttling_0_N0_ms_s_in_flow_3e9f8f1e", row.FlowControlTimeMsPerSec)
                    : Loc.Instance.Format("L_Transport_is_throttling_0_N1_resent_messag_e7e89c55", row.ResentMessagesPerSec);

            Add(issues, AgIssueSeverity.Warning, "Transport", row.Instance, detail,
                Loc.Instance["L_The_link_not_the_workload_is_setting_the_p_7dd08bda"]);
        }
    }

    private static void CheckConfiguration(AgSnapshot snapshot, AgCapabilities caps, List<AgIssueRow> issues)
    {
        if (caps != null && !caps.IsHealthSessionRunning)
        {
            Add(issues, AgIssueSeverity.Information, "Diagnostics", caps.ServerName ?? Loc.Instance["L_server_a8441eb3"],
                Loc.Instance["L_The_AlwaysOn_health_extended_event_session_1c831eeb"],
                Loc.Instance["L_The_Errors_tab_has_nothing_to_read_and_the_4b9f2071"]);
        }

        // Backup preference that cannot be honoured: SECONDARY_ONLY with no eligible secondary means the
        // scripted backup job silently backs nothing up.
        foreach (var group in snapshot.Groups)
        {
            if (!AgReplicaRow.IsState(group.AutomatedBackupPreference, "SECONDARY_ONLY")) continue;

            var secondaries = snapshot.Replicas
                .Where(r => string.Equals(r.AgName, group.Name, StringComparison.OrdinalIgnoreCase) && !AgReplicaRow.IsState(r.Role, "PRIMARY"))
                .ToList();

            if (secondaries.Count == 0 || secondaries.All(r => r.BackupPriority.GetValueOrDefault() == 0))
            {
                Add(issues, AgIssueSeverity.Warning, "Backups", group.Name,
                    Loc.Instance["L_Automated_backup_preference_is_SECONDARY_O_43dd8eb2"],
                    Loc.Instance["L_sys_fn_hadr_backup_is_preferred_replica_re_d2f0fff0"]);
            }
        }
    }

    /// <summary>
    /// When nothing fired, say so explicitly and list what was actually looked at.
    ///
    /// An empty grid is ambiguous — it reads equally as "healthy" and "this tab is broken" — and "no issues"
    /// without a scope is a claim the dashboard has not earned. This row is also where the vantage-point caveat
    /// belongs: from a secondary, several columns are NULL and the checks that depend on them did not run.
    /// </summary>
    private static void AddAllClear(AgSnapshot snapshot, List<AgIssueRow> issues)
    {
        if (issues.Any(i => i.Severity != AgIssueSeverity.Information)) return;

        string scope = Loc.Instance.Format("L_0_group_s_1_replica_s_2_database_replica_s_345674c3", snapshot.Groups.Count, snapshot.Replicas.Count, snapshot.Databases.Count);
        string detail = Loc.Instance.Format("L_No_problems_found_across_0_07537413", scope);

        bool onSecondary = !string.IsNullOrEmpty(snapshot.LocalRole) && !AgReplicaRow.IsState(snapshot.LocalRole, "PRIMARY");
        string recommendation = onSecondary
            ? Loc.Instance["L_Checked_quorum_replica_connection_and_heal_c289f573"]
            : Loc.Instance["L_Checked_quorum_replica_connection_and_heal_e864e6c9"];

        issues.Insert(0, new AgIssueRow
        {
            Severity = AgIssueSeverity.Information,
            Area = "Summary",
            Subject = snapshot.ServerName ?? Loc.Instance["L_server_a8441eb3"],
            Detail = detail,
            Recommendation = recommendation
        });
    }

    // -------------------------------------------------------------------------------------------------
    // Formatting — the findings are read as prose, so numbers get units here rather than in the XAML
    // -------------------------------------------------------------------------------------------------

    private static string Describe(double? seconds)
    {
        if (seconds == null || double.IsNaN(seconds.Value) || double.IsInfinity(seconds.Value) || seconds < 0) return Loc.Instance["L_an_unknown_time_e5d8e78c"];
        if (seconds < 1) return Loc.Instance["L_under_a_second_85e04037"];
        if (seconds < 60) return $"{seconds.Value:N0}s";
        if (seconds < 3600) return TimeSpan.FromSeconds(seconds.Value).ToString(@"m\m\ ss\s");
        if (seconds < 86400) return TimeSpan.FromSeconds(seconds.Value).ToString(@"h\h\ mm\m");
        return TimeSpan.FromSeconds(seconds.Value).ToString(@"d\d\ h\h");
    }

    private static string FormatKb(long? kb)
    {
        if (kb == null) return Loc.Instance["L_unknown_50d8b4a9"];
        double value = kb.Value;
        if (value >= 1024d * 1024d) return (value / (1024d * 1024d)).ToString("N2") + " GB";
        if (value >= 1024d) return (value / 1024d).ToString("N1") + " MB";
        return value.ToString("N0") + " KB";
    }
}
