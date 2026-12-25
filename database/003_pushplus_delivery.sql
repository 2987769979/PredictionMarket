-- 在发起请求前登记每次尝试。以真实开始时间计算滑动窗口，进程重启后仍然有效。
CREATE TABLE IF NOT EXISTS push_attempt (
    message_id BIGINT NOT NULL,
    attempt INT NOT NULL,
    started BIGINT NOT NULL,
    route VARCHAR(12) NOT NULL,
    fingerprint CHAR(64) NULL,
    state VARCHAR(16) NOT NULL DEFAULT 'leased',
    detail VARCHAR(160) NOT NULL DEFAULT '发送中',
    elapsed INT NULL,
    retry_at BIGINT NULL,
    PRIMARY KEY(message_id,attempt),
    KEY ix_push_time(started),
    KEY ix_push_content(fingerprint,started),
    FOREIGN KEY(message_id) REFERENCES outbox(id)
);
-- 受理后不再重发。回执查询有独立的调度时间，不能占用实时预测的发送队列。
CREATE TABLE IF NOT EXISTS push_receipt (
    message_id BIGINT PRIMARY KEY,
    short_code VARCHAR(4096) NOT NULL,
    accepted BIGINT NOT NULL,
    state VARCHAR(16) NOT NULL DEFAULT 'submitted',
    checks INT NOT NULL DEFAULT 0,
    next_check BIGINT NULL,
    detail VARCHAR(160) NOT NULL,
    KEY ix_push_check(next_check),
    FOREIGN KEY(message_id) REFERENCES outbox(id)
);
