-- What the group-norm rule (Detection/GroupNorms) would have done to the reports a new member's score led to, since it is
-- recorded (2027-01). A report is dropped when their score under the rule stayed below the report level for the day around it.
-- "few" counts signs with too little data to judge, so it shows what only the common ones change.
-- The bar set beforehand (Daniel, 2027-01-02), at 30 decided reports: at least 3 false ones dropped, at most 1 confirmed.
-- No ids, names or text.  enf-sql prod -f tools/tuning/norms.sql
WITH scored AS MATERIALIZED (
    SELECT group_id, account_id, sign, mode, reported, outcome, detected_at, score_before, score_after,
           (evidence -> 'norm' ->> 'score')::int AS score, (evidence -> 'norm' ->> 'score_few')::int AS score_few,
           (evidence -> 'norm' ->> 'report_at')::int AS report_at
    FROM detections WHERE detected_at >= timestamptz '2027-01-02' AND evidence ? 'norm'
), reports AS (
    SELECT r.*, NOT EXISTS (SELECT 1 FROM scored s WHERE s.group_id = r.group_id AND s.account_id = r.account_id AND s.score >= s.report_at
                              AND s.detected_at BETWEEN r.detected_at - interval '1 day' AND r.detected_at + interval '1 day') AS dropped,
           NOT EXISTS (SELECT 1 FROM scored s WHERE s.group_id = r.group_id AND s.account_id = r.account_id AND s.score_few >= s.report_at
                         AND s.detected_at BETWEEN r.detected_at - interval '1 day' AND r.detected_at + interval '1 day') AS dropped_few
    FROM scored r WHERE r.reported AND r.score_before < r.report_at AND r.score_after >= r.report_at
      AND r.sign NOT IN ('similar_to_banned', 'name_impersonation', 'image_nsfw', 'profile_nsfw', 'banned_media', 'summoned_bot', 'added_bot')
      AND r.sign NOT LIKE 'edit\_%'
)
SELECT mode, CASE WHEN outcome IN ('fine', 'undone') THEN 'false' WHEN outcome IS NULL THEN 'undecided' ELSE 'confirmed' END AS decided,
       count(*) AS reports, count(*) FILTER (WHERE dropped) AS dropped, count(*) FILTER (WHERE dropped_few) AS dropped_common_only
FROM reports GROUP BY 1, 2 ORDER BY 1, 2;
