-- 每条业务消息只占一次配额，系统通知和悬浮窗分别记录投递与重试。
CREATE TABLE IF NOT EXISTS desktop_delivery (
    message_id BIGINT NOT NULL,
    channel VARCHAR(12) NOT NULL,
    status VARCHAR(16) NOT NULL DEFAULT 'queued',
    attempts INT NOT NULL DEFAULT 0,
    next_at BIGINT NOT NULL DEFAULT 0,
    lease_until BIGINT NOT NULL DEFAULT 0,
    result VARCHAR(140) NULL,
    updated BIGINT NOT NULL,
    PRIMARY KEY(message_id,channel),
    KEY ix_desktop_queue(status,next_at),
    FOREIGN KEY(message_id) REFERENCES outbox(id)
);
-- 升级时只接管还未提交的有效旧任务。旧记录不补发，也不伪造成新通道的记录。
INSERT IGNORE INTO desktop_delivery(message_id,channel,updated)
SELECT id,'native',created FROM outbox WHERE status IN ('queued','leased') AND submitted IS NULL;
UPDATE outbox SET status='queued' WHERE status='leased' AND submitted IS NULL;
