-- 时间均为 UTC 毫秒。保留首次可用时间，重复回补不覆盖已确认的收盘价。
CREATE TABLE IF NOT EXISTS bars(
 symbol VARCHAR(24) NOT NULL, period_ms INT NOT NULL, venue CHAR(1) NOT NULL, t BIGINT NOT NULL,
 o DECIMAL(28,10) NOT NULL,h DECIMAL(28,10) NOT NULL,l DECIMAL(28,10) NOT NULL,c DECIMAL(28,10) NOT NULL,
 volume DECIMAL(36,12) NOT NULL,buy DECIMAL(36,12) NOT NULL,trades BIGINT NOT NULL,
 oi DECIMAL(28,10),top_ratio DECIMAL(24,12),received BIGINT NOT NULL,metric_at BIGINT,source VARCHAR(12) NOT NULL,
 PRIMARY KEY(symbol,period_ms,venue,t), KEY ix_time(t)
);
CREATE TABLE IF NOT EXISTS settings(k VARCHAR(64) PRIMARY KEY,v LONGTEXT NOT NULL);
-- 当前生效版本与最新草稿分离，便于发布和回滚。
CREATE TABLE IF NOT EXISTS strategies(id INT PRIMARY KEY AUTO_INCREMENT, active_id INT NULL, notify BOOL NOT NULL DEFAULT TRUE);
CREATE TABLE IF NOT EXISTS versions(
 id INT AUTO_INCREMENT PRIMARY KEY,sid INT NOT NULL,rev INT NOT NULL,definition JSON NOT NULL,created BIGINT NOT NULL,
 tested JSON NULL, UNIQUE KEY(sid,rev),FOREIGN KEY(sid) REFERENCES strategies(id)
);
CREATE TABLE IF NOT EXISTS runs(
 id INT AUTO_INCREMENT PRIMARY KEY,created BIGINT NOT NULL,request_json JSON NOT NULL,status VARCHAR(16) NOT NULL,
 progress INT NOT NULL DEFAULT 0,results LONGTEXT, error_msg VARCHAR(300), data_hash CHAR(64)
);
-- 同一窗口只决策一次，保留每个版本独立的预测以及合并后的推送文本。
CREATE TABLE IF NOT EXISTS decisions(
 symbol VARCHAR(24) NOT NULL,period_ms INT NOT NULL,target BIGINT NOT NULL,decided BIGINT NOT NULL,
 snapshot JSON NOT NULL,hits JSON NOT NULL,reason VARCHAR(200) NOT NULL,body TEXT NOT NULL,
 notified BOOL NOT NULL, outcome INT,open_price DECIMAL(28,10),close_price DECIMAL(28,10),settled BIGINT,
 PRIMARY KEY(symbol,period_ms,target),KEY ix_settle(outcome,target)
);
CREATE TABLE IF NOT EXISTS signals(
 version_id INT NOT NULL, symbol VARCHAR(24) NOT NULL,period_ms INT NOT NULL,target BIGINT NOT NULL,direction INT NOT NULL,
 PRIMARY KEY(version_id,symbol,period_ms,target),KEY ix_target(target)
);
-- 代理结果与未来的官方结果独立保存。
CREATE TABLE IF NOT EXISTS official_results(
 vendor VARCHAR(64),market_id VARCHAR(128),target BIGINT NOT NULL,result_json JSON NOT NULL,PRIMARY KEY(vendor,market_id)
);
CREATE TABLE IF NOT EXISTS outbox(
 id BIGINT PRIMARY KEY AUTO_INCREMENT,event_key VARCHAR(120) UNIQUE NOT NULL,kind VARCHAR(16) NOT NULL,
 target BIGINT NOT NULL,created BIGINT NOT NULL,expires BIGINT NOT NULL,title VARCHAR(80) NOT NULL,
 body TEXT NOT NULL,status VARCHAR(16) NOT NULL DEFAULT 'queued',attempts INT NOT NULL DEFAULT 0,
 next_at BIGINT NOT NULL DEFAULT 0,lease_until BIGINT NOT NULL DEFAULT 0,submitted BIGINT,
 KEY ix_queue(status,next_at),KEY ix_kind(kind,created)
);
CREATE TABLE IF NOT EXISTS delivery_log(
 id BIGINT PRIMARY KEY AUTO_INCREMENT,message_id BIGINT NOT NULL,ts BIGINT NOT NULL,result VARCHAR(160) NOT NULL,elapsed INT NOT NULL
);
CREATE TABLE IF NOT EXISTS logs(
 id BIGINT PRIMARY KEY AUTO_INCREMENT,ts BIGINT NOT NULL,category VARCHAR(25) NOT NULL,detail VARCHAR(1000) NOT NULL
);
