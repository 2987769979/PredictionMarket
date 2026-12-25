-- 旧单与手动单保留 0，独立自动单记录实际命中的版本。模拟和实盘共用去重键。
ALTER TABLE prediction_orders
    ADD COLUMN version_id INT NOT NULL DEFAULT 0 AFTER origin,
    DROP INDEX target,
    ADD UNIQUE KEY uq_prediction_target_version (target, version_id);
