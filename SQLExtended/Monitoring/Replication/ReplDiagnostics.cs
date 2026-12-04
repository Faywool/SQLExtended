using System;
using System.Collections.Generic;
using System.Linq;
using SQLExtended.Localization;

namespace SQLExtended.Monitoring.Replication;

/// <summary>
/// The thresholds the replication rules judge against. Transactional replication normally runs a few seconds
/// behind, so the warning level starts well above that — a rule that fires on a healthy topology teaches people
/// to ignore the tab.
/// </summary>
internal sealed class ReplThresholds
{
    /// <summary>End-to-end latency (log reader + distribution) that counts as degraded, then as broken.</summary>
    public double LatencyWarningSeconds { get; set; } = 60d;
    public double LatencyCriticalSeconds { get; set; } = 300d;

    /// <summary>
    /// Fraction of the distribution retention period a subscription may go without activity before it is
    /// reported. Past 1.0 the expiry job deactivates it and it needs reinitializing, so the default leaves room.
    /// </summary>
    public double ExpiryWarningFraction { get; set; } = 0.75d;

    /// <summary>Undelivered command count above which a backlog is reported. Only ever set by the on-demand load.</summary>
    public long PendingCommandWarning { get; set; } = 100_000L;
}

/// <summary>
/// Turns a collected <see cref="ReplSnapshot"/> into a ranked list of findings.
///
/// Replication needs this more than Always On does. Its state is spread over four history tables that store
/// numeric run statuses with no descriptive column, latency in milliseconds in one place and seconds in another,
/// and the two failures that actually take a server down — a subscription about to expire, and a publisher log
/// that cannot truncate — are not expressed as a status anywhere at all. A grid of raw columns leaves the reader
/// to know all of that; this does not.
///
/// The severity choices worth defending:
///  * A <b>deactivated subscription</b> is critical even though nothing is erroring. It has passed the
///    distribution retention window, and the fix is a reinitialize and a fresh snapshot, not a restart.
///  * A <b>published log held by REPLICATION</b> is critical once the log is nearly full and a warning before
///    that, because the consequence is a full disk rather than stale data.
///  * A <b>disabled agent job</b> is a warning rather than an error: it is often deliberate during maintenance,
///    but nothing will move until it is back, and no latency figure says so.
///
/// Pure and side-effect free apart from filling <see cref="ReplSnapshot.Issues"/>.
/// </summary>
internal static class ReplDiagnostics
{
    public static void Evaluate(ReplSnapshot snapshot, ReplCapabilities caps, ReplThresholds thresholds)
    {
        if (snapshot == null || !snapshot.IsAvailable) return;
        thresholds = thresholds ?? new ReplThresholds();

        var issues = snapshot.Issues;
        issues.Clear();

        CheckTopology(snapshot, caps, issues);
        CheckSubscriptions(snapshot, thresholds, issues);
        CheckAgents(snapshot, issues);
        CheckPublications(snapshot, issues);
        CheckPublisherDatabases(snapshot, thresholds, issues);

        issues.Sort((a, b) =>
        {
            int bySeverity = a.Severity.CompareTo(b.Severity);
            if (bySeverity != 0) return bySeverity;
            int byArea = string.Compare(a.Area, b.Area, StringComparison.OrdinalIgnoreCase);
            return byArea != 0 ? byArea : string.Compare(a.Subject, b.Subject, StringComparison.OrdinalIgnoreCase);
        });

        AddAllClear(snapshot, caps, issues);
    }

    private static void Add(List<ReplIssueRow> issues, ReplIssueSeverity severity, string area, string subject, string detail, string recommendation) =>
        issues.Add(new ReplIssueRow { Severity = severity, Area = area, Subject = subject, Detail = detail, Recommendation = recommendation });

    // -------------------------------------------------------------------------------------------------
    // Topology — what this connection can and cannot see
    // -------------------------------------------------------------------------------------------------

    /// <summary>
    /// Says what is missing from the picture before the reader concludes anything from an empty grid. A publisher
    /// with a remote distributor legitimately shows no subscriptions here, and that must not read as "no
    /// subscriptions exist".
    /// </summary>
    private static void CheckTopology(ReplSnapshot snapshot, ReplCapabilities caps, List<ReplIssueRow> issues)
    {
        var role = snapshot.Role;
        string server = snapshot.ServerName ?? Loc.Instance["L_server_a8441eb3"];

        if (!role.IsDistributor)
        {
            string distributor = string.IsNullOrWhiteSpace(role.DistributorName) ? null : role.DistributorName;
            Add(issues, ReplIssueSeverity.Information, Loc.Instance["L_Topology_3aedd475"], server,
                distributor != null
                    ? Loc.Instance.Format("L_This_instance_is_not_the_distributor_its_d_dc6815fb", distributor)
                    : Loc.Instance["L_This_instance_is_not_a_distributor_so_the_73b10c6f"],
                Loc.Instance["L_Publications_subscriptions_agents_and_erro_f5911fc5"]);
        }

        if (caps != null && role.IsDistributor && !caps.CanReadJobs)
        {
            Add(issues, ReplIssueSeverity.Information, Loc.Instance["L_Topology_3aedd475"], server,
                Loc.Instance["L_msdb_is_not_readable_by_this_login_so_the_5d8b7338"],
                Loc.Instance["L_Job_enabled_and_running_state_come_from_ms_21e2b045"]);
        }

        if (role.MaxDistributionRetentionHours != null)
        {
            Add(issues, ReplIssueSeverity.Information, Loc.Instance["L_Topology_3aedd475"], role.DistributorName ?? snapshot.ServerName ?? Loc.Instance["L_distributor_c4ce4452"],
                Loc.Instance.Format("L_Distribution_retention_is_0_to_1_history_r_84a9cf35", Describe(role.MinDistributionRetentionHours), Describe(role.MaxDistributionRetentionHours), Describe(role.HistoryRetentionHours)),
                Loc.Instance["L_A_subscription_that_goes_without_activity_03c8cd04"]);
        }
    }

    // -------------------------------------------------------------------------------------------------
    // Subscriptions — the rows that answer "is it working"
    // -------------------------------------------------------------------------------------------------

    private static void CheckSubscriptions(ReplSnapshot snapshot, ReplThresholds thresholds, List<ReplIssueRow> issues)
    {
        foreach (var sub in snapshot.Subscriptions)
        {
            string subject = $"{sub.Publication} → {sub.Subscriber}.{sub.SubscriberDb}";

            if (sub.StatusKind == ReplSubscriptionStatus.Inactive)
            {
                Add(issues, ReplIssueSeverity.Critical, Loc.Instance["L_Subscription_8fde48f3"], subject,
                    Loc.Instance["L_The_subscription_is_marked_inactive_6ec6dd17"],
                    Loc.Instance["L_It_went_longer_than_the_distribution_reten_bc8ce290"]);
            }

            if (sub.RunStatus == ReplRunStatus.Failed)
            {
                string error = string.IsNullOrWhiteSpace(sub.LastError) ? sub.LastComment : sub.LastError;
                Add(issues, ReplIssueSeverity.Critical, Loc.Instance["L_Subscription_8fde48f3"], subject,
                    Loc.Instance["L_The_distribution_agent_s_last_run_failed_2605c8c3"] + (string.IsNullOrWhiteSpace(error) ? "" : " " + Trim(error)),
                    Loc.Instance["L_Nothing_is_being_applied_at_the_subscriber_00608254"]);
            }
            else if (sub.RunStatus == ReplRunStatus.Retrying)
            {
                Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Subscription_8fde48f3"], subject,
                    Loc.Instance["L_The_distribution_agent_is_retrying_b48e7b49"] + (string.IsNullOrWhiteSpace(sub.LastComment) ? "" : " " + Trim(sub.LastComment)),
                    Loc.Instance["L_A_transient_failure_the_agent_expects_to_r_a6e55018"]);
            }

            double? latency = sub.TotalLatencySeconds;
            if (latency != null)
            {
                if (latency > thresholds.LatencyCriticalSeconds)
                {
                    Add(issues, ReplIssueSeverity.Critical, Loc.Instance["L_Latency_3e399725"], subject,
                        Loc.Instance.Format("L_End_to_end_latency_is_0_1_log_reader_2_dis_9a1eabe5", Describe(latency.Value / 3600d), Describe(sub.LogReaderLatencySeconds / 3600d), Describe(sub.DistributionLatencySeconds / 3600d)),
                        Loc.Instance["L_The_subscriber_is_that_far_behind_the_publ_1030bd05"]);
                }
                else if (latency > thresholds.LatencyWarningSeconds)
                {
                    Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Latency_3e399725"], subject,
                        Loc.Instance.Format("L_End_to_end_latency_is_0_9d9ef3c0", Describe(latency.Value / 3600d)),
                        Loc.Instance["L_Above_the_warning_threshold_but_still_movi_0aedc733"]);
                }
            }

            // The age and the fraction are the server-measured ones on the row (DATEDIFF on the distributor), not a
            // second subtraction of the local clock here — otherwise this finding could disagree with the grid's
            // tint by the size of the client's clock offset.
            double? used = sub.RetentionUsedFraction;
            if (used != null && used >= 1d)
            {
                Add(issues, ReplIssueSeverity.Critical, Loc.Instance["L_Expiry_ba8f571e"], subject,
                    Loc.Instance.Format("L_No_activity_for_0_past_the_1_distribution_88824f3b", Describe(sub.HoursSinceActivity), Describe(sub.RetentionHours)),
                    Loc.Instance["L_The_subscription_is_at_or_past_expiry_Expe_1ee8af48"]);
            }
            else if (used != null && used > thresholds.ExpiryWarningFraction)
            {
                Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Expiry_ba8f571e"], subject,
                    Loc.Instance.Format("L_No_activity_for_0_of_a_1_retention_window_41346c92", Describe(sub.HoursSinceActivity), Describe(sub.RetentionHours), used.Value * 100),
                    Loc.Instance["L_Get_the_agent_running_again_before_the_win_7ac71fcf"]);
            }

            if (sub.JobEnabled == false)
            {
                string job = string.IsNullOrEmpty(sub.JobName)
                    ? Loc.Instance["L_The_agent_s_SQL_Server_Agent_job_is_disabl_3cb98bcb"]
                    : Loc.Instance.Format("L_The_agent_s_SQL_Server_Agent_job_0_is_disa_35126ff5", sub.JobName);
                Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Agent_job_e16f7c63"], subject,
                    job,
                    Loc.Instance["L_Nothing_will_be_delivered_until_it_is_enab_46b48dc8"]);
            }

            if (sub.UndeliveredCommands.GetValueOrDefault() > thresholds.PendingCommandWarning)
            {
                Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Backlog_1fe3af46"], subject,
                    Loc.Instance.Format("L_0_N0_undelivered_command_s_queued_in_the_d_51ebc595", sub.UndeliveredCommands),
                    Loc.Instance["L_Refresh_the_pending_counts_again_in_a_minu_6e29a74e"]);
            }
        }
    }

    // -------------------------------------------------------------------------------------------------
    // Agents and publications
    // -------------------------------------------------------------------------------------------------

    private static void CheckAgents(ReplSnapshot snapshot, List<ReplIssueRow> issues)
    {
        foreach (var agent in snapshot.Agents)
        {
            // Distribution-agent failures are already reported against their subscription, which names the
            // publication and subscriber — a far more useful subject than the agent's own generated name.
            if (agent.AgentType == ReplAgentType.Distribution) continue;

            string subject = Describe(agent);

            if (agent.RunStatus == ReplRunStatus.Failed)
            {
                string error = string.IsNullOrWhiteSpace(agent.LastError) ? agent.Comments : agent.LastError;
                var severity = agent.AgentType == ReplAgentType.LogReader ? ReplIssueSeverity.Critical : ReplIssueSeverity.Warning;

                Add(issues, severity, agent.AgentTypeText, subject,
                    Loc.Instance["L_The_agent_s_last_run_failed_464acfcb"] + (string.IsNullOrWhiteSpace(error) ? "" : " " + Trim(error)),
                    agent.AgentType == ReplAgentType.LogReader
                        ? Loc.Instance["L_Nothing_is_reaching_the_distributor_from_t_cce62fb3"]
                        : Loc.Instance["L_The_snapshot_or_merge_run_did_not_complete_a41d027b"]);
            }
            else if (agent.RunStatus == ReplRunStatus.Retrying)
            {
                Add(issues, ReplIssueSeverity.Warning, agent.AgentTypeText, subject,
                    Loc.Instance["L_The_agent_is_retrying_f91d6da1"] + (string.IsNullOrWhiteSpace(agent.Comments) ? "" : " " + Trim(agent.Comments)),
                    Loc.Instance["L_Transient_by_design_Worth_a_second_look_if_bc10f13b"]);
            }

            if (agent.JobEnabled == false)
            {
                string job = string.IsNullOrEmpty(agent.JobName)
                    ? Loc.Instance["L_The_agent_s_SQL_Server_Agent_job_is_disabl_3cb98bcb"]
                    : Loc.Instance.Format("L_The_agent_s_SQL_Server_Agent_job_0_is_disa_35126ff5", agent.JobName);
                Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Agent_job_e16f7c63"], subject,
                    job,
                    Loc.Instance["L_The_agent_cannot_run_at_all_until_the_job_59b79249"]);
            }

            if (agent.Conflicts.GetValueOrDefault() > 0)
            {
                Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Merge_ea8f0d02"], subject,
                    Loc.Instance.Format("L_The_last_merge_session_resolved_0_N0_confl_94a05e74", agent.Conflicts),
                    Loc.Instance["L_Merge_replication_resolves_conflicts_silen_7a15ff3c"]);
            }
        }
    }

    private static void CheckPublications(ReplSnapshot snapshot, List<ReplIssueRow> issues)
    {
        foreach (var publication in snapshot.Publications)
        {
            string subject = $"{publication.Publisher}.{publication.PublisherDb} / {publication.Publication}";

            if (publication.SnapshotStatus == ReplRunStatus.Failed)
            {
                Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Snapshot_b08ae37e"], subject,
                    Loc.Instance["L_The_publication_s_last_snapshot_run_failed_3b076420"],
                    Loc.Instance["L_Existing_subscriptions_keep_flowing_but_a_ef81e185"]);
            }

            if (publication.SubscriptionCount == 0)
            {
                Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Publication_e00441c4"], subject,
                    Loc.Instance["L_The_publication_has_no_subscriptions_49c21d59"],
                    Loc.Instance["L_For_a_transactional_publication_the_log_re_514e0bbc"]);
            }
        }
    }

    // -------------------------------------------------------------------------------------------------
    // Publisher side — the failure that costs you the server rather than just the data
    // -------------------------------------------------------------------------------------------------

    private static void CheckPublisherDatabases(ReplSnapshot snapshot, ReplThresholds thresholds, List<ReplIssueRow> issues)
    {
        foreach (var db in snapshot.PublisherDatabases)
        {
            if (db.IsLogHeldByReplication)
            {
                bool nearlyFull = db.LogPercentUsed.GetValueOrDefault() >= 80d;
                string detail = db.LogPercentUsed == null
                    ? Loc.Instance["L_log_reuse_wait_desc_is_REPLICATION_the_tra_1accdb97"]
                    : Loc.Instance.Format("L_log_reuse_wait_desc_is_REPLICATION_the_tra_9fc5b111", db.LogPercentUsed.Value);

                Add(issues, nearlyFull ? ReplIssueSeverity.Critical : ReplIssueSeverity.Warning, Loc.Instance["L_Publisher_log_e56d04cf"], db.DatabaseName,
                    detail,
                    nearlyFull
                        ? Loc.Instance["L_This_is_how_stalled_replication_takes_an_i_9b04a785"]
                        : Loc.Instance["L_The_log_reader_has_not_yet_drained_the_cha_e124b3ea"]);
            }

            if (db.ReplicationLatencySeconds.GetValueOrDefault() > thresholds.LatencyWarningSeconds)
            {
                Add(issues, ReplIssueSeverity.Warning, Loc.Instance["L_Publisher_log_e56d04cf"], db.DatabaseName,
                    Loc.Instance.Format("L_sp_replcounters_reports_0_of_replication_l_2a5cbc1a", Describe(db.ReplicationLatencySeconds / 3600d), db.ReplicatedTransactions),
                    Loc.Instance["L_This_is_the_publisher_s_own_measure_of_how_72855afe"]);
            }

            if (db.IsPublished && string.Equals(db.RecoveryModel, "SIMPLE", StringComparison.OrdinalIgnoreCase))
            {
                Add(issues, ReplIssueSeverity.Information, Loc.Instance["L_Publisher_log_e56d04cf"], db.DatabaseName,
                    Loc.Instance["L_The_database_is_published_and_in_SIMPLE_re_25de9553"],
                    Loc.Instance["L_Transactional_replication_works_in_SIMPLE_295cf618"]);
            }
        }
    }

    /// <summary>
    /// When nothing fired, say so and list what was looked at. An empty grid reads equally as "healthy" and as
    /// "this tab is broken", and "no issues" without a scope is a claim the dashboard has not earned.
    /// </summary>
    private static void AddAllClear(ReplSnapshot snapshot, ReplCapabilities caps, List<ReplIssueRow> issues)
    {
        if (issues.Any(i => i.Severity != ReplIssueSeverity.Information)) return;

        string scope = string.Join(", ",
            Loc.Instance.Format("L_0_publication_s_03fd7129", snapshot.Publications.Count),
            Loc.Instance.Format("L_0_subscription_s_7473dc77", snapshot.Subscriptions.Count),
            Loc.Instance.Format("L_0_agent_s_9d49a642", snapshot.Agents.Count));
        string roles = caps?.DescribeRoles() ?? "";

        string recommendation = Loc.Instance["L_Checked_agent_run_status_and_errors_end_to_54e4bb12"];

        if (!snapshot.Role.IsDistributor)
            recommendation += " " + Loc.Instance["L_This_connection_is_not_the_distributor_so_a67acc8d"];

        issues.Insert(0, new ReplIssueRow
        {
            Severity = ReplIssueSeverity.Information,
            Area = Loc.Instance["L_Summary_12b71c3e"],
            Subject = snapshot.ServerName ?? Loc.Instance["L_server_a8441eb3"],
            Detail = string.IsNullOrEmpty(roles)
                ? Loc.Instance.Format("L_No_problems_found_across_0_07537413", scope)
                : Loc.Instance.Format("L_No_problems_found_across_0_this_instance_i_3ded5970", scope, roles),
            Recommendation = recommendation
        });
    }

    // -------------------------------------------------------------------------------------------------
    // Formatting — findings are read as prose, so numbers get units here rather than in the XAML
    // -------------------------------------------------------------------------------------------------

    private static string Describe(ReplAgentRow agent)
    {
        if (agent.AgentType == ReplAgentType.LogReader) return $"{agent.Publisher}.{agent.PublisherDb}";
        if (!string.IsNullOrEmpty(agent.Subscriber)) return $"{agent.Publication} → {agent.Subscriber}.{agent.SubscriberDb}";
        return $"{agent.Publisher}.{agent.PublisherDb} / {agent.Publication}";
    }

    /// <summary>Formats an hour count as a readable duration. Hours because every retention value here is in hours.</summary>
    private static string Describe(double? hours)
    {
        if (hours == null || double.IsNaN(hours.Value) || double.IsInfinity(hours.Value) || hours < 0) return Loc.Instance["L_an_unknown_time_e5d8e78c"];

        double seconds = hours.Value * 3600d;
        if (seconds < 1) return Loc.Instance["L_under_a_second_85e04037"];
        if (seconds < 60) return $"{seconds:N0}s";
        if (seconds < 3600) return TimeSpan.FromSeconds(seconds).ToString(@"m\m\ ss\s");
        if (seconds < 86400) return TimeSpan.FromSeconds(seconds).ToString(@"h\h\ mm\m");
        return TimeSpan.FromSeconds(seconds).ToString(@"d\d\ h\h");
    }

    /// <summary>Collapses an agent comment or error onto one line — they routinely arrive with embedded newlines.</summary>
    private static string Trim(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return text.Replace('\r', ' ').Replace('\n', ' ').Trim();
    }
}
