-- 每个 BTC 5 分钟场次只有一个名额。手动、自动、模拟、实盘共用，异常和拒单均不重投。
CREATE TABLE IF NOT EXISTS prediction_orders (
 id BIGINT PRIMARY KEY AUTO_INCREMENT,
 target BIGINT NOT NULL UNIQUE, created BIGINT NOT NULL,
 live BOOL NOT NULL, origin VARCHAR(12) NOT NULL, reasons TEXT NOT NULL,
 direction INT NOT NULL, amount DECIMAL(18,2) NOT NULL, price DECIMAL(24,12) NOT NULL,
 shares DECIMAL(36,18) NOT NULL, fee DECIMAL(36,18) NOT NULL, status VARCHAR(16) NOT NULL,
 wallet VARCHAR(64), topic BIGINT, market BIGINT, token VARCHAR(128), external_order VARCHAR(128),
 detail VARCHAR(240) NOT NULL, filled_amount DECIMAL(30,12), filled_shares DECIMAL(36,18),
 payout DECIMAL(24,12), resolved BIGINT,
 KEY ix_prediction_day(live,created), KEY ix_prediction_status(status,target)
);
