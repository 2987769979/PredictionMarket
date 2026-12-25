-- 失败重试改为六秒间隔。仅调整上一版默认的三秒值，用户自行设置的其他值继续保留。
UPDATE settings
SET v=JSON_SET(v,'$.retryDelaySeconds',6)
WHERE k='trade.plan' AND (
    JSON_EXTRACT(v,'$.retryDelaySeconds') IS NULL OR
    JSON_EXTRACT(v,'$.retryDelaySeconds')=3
);
