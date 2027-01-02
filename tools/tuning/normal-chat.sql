-- What comparing with ordinary talk (Detection/NormalChat) makes of text matches with removed messages, since it is recorded
-- (2027-01), by what the admins decided. report: would be reported; ordinary: dropped as what everyone there says; few: too
-- little ordinary talk to tell. Near misses (from 0.86) are not reported now and would be under the rule when "report".
-- No ids, names or text.  enf-sql prod -f tools/tuning/normal-chat.sql
WITH seen AS (
    SELECT CASE WHEN reported THEN 'reported now' ELSE 'matched, not reported' END AS now, evidence -> 'normal' ->> 'state' AS rule,
           outcome IN ('fine', 'undone') AS false_report, outcome IS NOT NULL AND outcome NOT IN ('fine', 'undone') AS confirmed
    FROM detections WHERE sign = 'similar_to_banned' AND detected_at >= timestamptz '2027-01-02' AND evidence -> 'normal' ->> 'state' IS NOT NULL
    UNION ALL
    SELECT 'near miss', n.evidence -> 'normal' ->> 'state',
           EXISTS (SELECT 1 FROM member_labels l WHERE l.group_id = n.group_id AND l.account_id = n.account_id AND l.label = 'fine'
                     AND l.decided_at BETWEEN n.detected_at AND n.detected_at + interval '30 days'),
           EXISTS (SELECT 1 FROM member_labels l WHERE l.group_id = n.group_id AND l.account_id = n.account_id AND l.label = 'bad'
                     AND l.undone_at IS NULL AND l.decided_at BETWEEN n.detected_at AND n.detected_at + interval '30 days')
    FROM detection_near_misses n
    WHERE n.sign = 'similar_to_banned' AND n.detected_at >= timestamptz '2027-01-02' AND n.evidence -> 'normal' ->> 'state' IS NOT NULL
)
SELECT now, rule, count(*) AS matches, count(*) FILTER (WHERE false_report) AS marked_false, count(*) FILTER (WHERE confirmed) AS confirmed,
       count(*) FILTER (WHERE NOT false_report AND NOT confirmed) AS undecided
FROM seen GROUP BY 1, 2 ORDER BY 1, 2;
