"""Persistent, account-to-account FUT transfer market.

The market database is authoritative for listing state, item identity and coin
escrow.  FIFA-facing player databases remain compatibility projections only;
they are reconciled from this journal after a restart.  No CPU/fake listings
are created here.
"""
from __future__ import annotations

import contextlib
import hashlib
import json
import sqlite3
import threading
import time
import uuid
from pathlib import Path
from typing import Any, Iterator


class MarketError(RuntimeError):
    def __init__(self, reason: str, *, minimum_bid: int = 0):
        super().__init__(reason)
        self.reason = reason
        self.minimum_bid = int(minimum_bid)


def _now() -> int:
    return int(time.time())


def _item_json(value: Any) -> str:
    return json.dumps(value, separators=(",", ":"), sort_keys=True)


class SharedMarket:
    """SQL-backed market supporting SQLite tests and PostgreSQL production."""

    def __init__(self, database_url: str, sqlite_path: Path):
        self.database_url = str(database_url or "").strip()
        self.sqlite_path = Path(sqlite_path)
        self.postgres = self.database_url.startswith(("postgresql://", "postgres://"))
        self.lock = threading.RLock()
        self._timing = threading.local()
        self._psycopg = None
        if self.postgres:
            from pgdriver import driver  # AntiRevival 20 Server: bundled libpq, psycopg-compatible
            self._psycopg = driver
        else:
            if self.database_url.startswith("sqlite:///"):
                self.sqlite_path = Path(self.database_url[len("sqlite:///"):])
            self.sqlite_path.parent.mkdir(parents=True, exist_ok=True)
        self._init()

    def _connect(self):
        if self.postgres:
            return self._psycopg.connect(self.database_url, autocommit=False)
        conn = sqlite3.connect(self.sqlite_path, timeout=30, isolation_level=None)
        conn.row_factory = sqlite3.Row
        conn.execute("PRAGMA foreign_keys=ON")
        conn.execute("PRAGMA busy_timeout=30000")
        return conn

    def _sql(self, value: str) -> str:
        return value.replace("?", "%s") if self.postgres else value

    @contextlib.contextmanager
    def transaction(self) -> Iterator[Any]:
        started = time.perf_counter()
        with self.lock:
            conn = self._connect()
            try:
                if self.postgres:
                    with conn.transaction():
                        yield conn
                else:
                    conn.execute("BEGIN IMMEDIATE")
                    yield conn
                    conn.commit()
            except Exception:
                if not self.postgres:
                    conn.rollback()
                raise
            finally:
                conn.close()
                self._timing.db_seconds = getattr(self._timing, "db_seconds", 0.0) + (time.perf_counter() - started)

    def reset_timing(self) -> None:
        self._timing.db_seconds = 0.0

    def consume_db_timing_ms(self) -> float:
        value = float(getattr(self._timing, "db_seconds", 0.0)) * 1000.0
        self._timing.db_seconds = 0.0
        return value

    def _execute(self, conn: Any, sql: str, args: tuple[Any, ...] = ()):
        if self.postgres:
            cur = conn.cursor()
            cur.execute(self._sql(sql), args)
            return cur
        return conn.execute(sql, args)

    @staticmethod
    def _row_dict(cur: Any, row: Any) -> dict[str, Any] | None:
        if row is None:
            return None
        if isinstance(row, sqlite3.Row):
            return dict(row)
        names = [getattr(col, "name", col[0]) for col in cur.description]
        return dict(zip(names, row))

    def _one(self, conn: Any, sql: str, args: tuple[Any, ...] = ()) -> dict[str, Any] | None:
        cur = self._execute(conn, sql, args)
        return self._row_dict(cur, cur.fetchone())

    def _many(self, conn: Any, sql: str, args: tuple[Any, ...] = ()) -> list[dict[str, Any]]:
        cur = self._execute(conn, sql, args)
        return [self._row_dict(cur, row) or {} for row in cur.fetchall()]

    def _init(self) -> None:
        bigint_pk = "BIGINT PRIMARY KEY" if self.postgres else "INTEGER PRIMARY KEY"
        boolean = "BOOLEAN" if self.postgres else "INTEGER"
        statements = [
            "CREATE TABLE IF NOT EXISTS market_meta(name TEXT PRIMARY KEY,value BIGINT NOT NULL)",
            f"CREATE TABLE IF NOT EXISTS market_wallets(persona_id {bigint_pk},balance BIGINT NOT NULL CHECK(balance>=0),updated_at BIGINT NOT NULL)",
            "CREATE TABLE IF NOT EXISTS market_items(item_uid TEXT PRIMARY KEY,origin_persona_id BIGINT NOT NULL,origin_item_id BIGINT NOT NULL,current_owner_persona_id BIGINT,current_item_id BIGINT,item_json TEXT NOT NULL,state TEXT NOT NULL,version BIGINT NOT NULL DEFAULT 1,updated_at BIGINT NOT NULL,UNIQUE(origin_persona_id,origin_item_id))",
            f"CREATE TABLE IF NOT EXISTS market_listings(trade_id {bigint_pk},item_uid TEXT NOT NULL REFERENCES market_items(item_uid),seller_account_id TEXT NOT NULL,seller_persona_id BIGINT NOT NULL,seller_club_id BIGINT NOT NULL,seller_session_id TEXT NOT NULL,seller_name TEXT NOT NULL,buyer_account_id TEXT,buyer_persona_id BIGINT,starting_bid BIGINT NOT NULL,current_bid BIGINT NOT NULL DEFAULT 0,buy_now_price BIGINT NOT NULL,highest_bidder_account_id TEXT,highest_bidder_persona_id BIGINT,created_at BIGINT NOT NULL,expires_at BIGINT NOT NULL,duration BIGINT NOT NULL,status TEXT NOT NULL,coins_settled {boolean} NOT NULL DEFAULT FALSE,cleared_at BIGINT,resource_id BIGINT NOT NULL,item_type TEXT NOT NULL,rating INTEGER NOT NULL DEFAULT 0,rareflag INTEGER NOT NULL DEFAULT 0,position TEXT NOT NULL DEFAULT '',nation INTEGER NOT NULL DEFAULT 0,league INTEGER NOT NULL DEFAULT 0,team INTEGER NOT NULL DEFAULT 0,asset_id BIGINT NOT NULL DEFAULT 0,definition_id BIGINT NOT NULL DEFAULT 0)",
            "CREATE TABLE IF NOT EXISTS market_bid_holds(trade_id BIGINT NOT NULL REFERENCES market_listings(trade_id),bidder_account_id TEXT NOT NULL,bidder_persona_id BIGINT NOT NULL,amount BIGINT NOT NULL,updated_at BIGINT NOT NULL,PRIMARY KEY(trade_id,bidder_persona_id))",
            "CREATE TABLE IF NOT EXISTS market_watchlist(persona_id BIGINT NOT NULL,trade_id BIGINT NOT NULL REFERENCES market_listings(trade_id),created_at BIGINT NOT NULL,PRIMARY KEY(persona_id,trade_id))",
            "CREATE TABLE IF NOT EXISTS market_ledger(entry_id TEXT PRIMARY KEY,persona_id BIGINT NOT NULL,trade_id BIGINT,delta BIGINT NOT NULL,balance_after BIGINT NOT NULL,reason TEXT NOT NULL,created_at BIGINT NOT NULL)",
            "CREATE TABLE IF NOT EXISTS market_projection_jobs(job_id TEXT PRIMARY KEY,trade_id BIGINT NOT NULL,persona_id BIGINT NOT NULL,kind TEXT NOT NULL,status TEXT NOT NULL DEFAULT 'pending',attempts INTEGER NOT NULL DEFAULT 0,last_error TEXT NOT NULL DEFAULT '',created_at BIGINT NOT NULL,updated_at BIGINT NOT NULL)",
            "CREATE INDEX IF NOT EXISTS market_listing_search ON market_listings(status,item_type,buy_now_price,expires_at)",
            "CREATE INDEX IF NOT EXISTS market_listing_bid_search ON market_listings(status,current_bid,starting_bid)",
            "CREATE INDEX IF NOT EXISTS market_listing_player_filters ON market_listings(status,asset_id,definition_id,position,nation,league,team,rating,rareflag)",
            "CREATE INDEX IF NOT EXISTS market_listing_seller ON market_listings(seller_persona_id,status,created_at)",
            "CREATE INDEX IF NOT EXISTS market_listing_buyer ON market_listings(buyer_persona_id,status,created_at)",
            "CREATE INDEX IF NOT EXISTS market_expiration ON market_listings(status,expires_at)",
            "CREATE UNIQUE INDEX IF NOT EXISTS market_one_live_listing_per_item ON market_listings(item_uid) WHERE status='active'",
        ]
        with self.transaction() as conn:
            for statement in statements:
                self._execute(conn, statement)
            # Additive upgrade for FAST_LOAD_FIX databases initialized by an
            # earlier development build of this market module.
            if self.postgres:
                existing_columns = {
                    str(row["column_name"]) for row in self._many(
                        conn,
                        "SELECT column_name FROM information_schema.columns WHERE table_name='market_listings'",
                    )
                }
            else:
                existing_columns = {
                    str(row["name"]) for row in self._many(conn, "PRAGMA table_info(market_listings)")
                }
            additions = {
                "seller_account_id": "TEXT NOT NULL DEFAULT ''",
                "seller_club_id": "BIGINT NOT NULL DEFAULT 0",
                "buyer_account_id": "TEXT",
                "highest_bidder_account_id": "TEXT",
            }
            for name, declaration in additions.items():
                if name not in existing_columns:
                    self._execute(conn, f"ALTER TABLE market_listings ADD COLUMN {name} {declaration}")
            if self.postgres:
                hold_columns = {
                    str(row["column_name"]) for row in self._many(
                        conn,
                        "SELECT column_name FROM information_schema.columns WHERE table_name='market_bid_holds'",
                    )
                }
            else:
                hold_columns = {
                    str(row["name"]) for row in self._many(conn, "PRAGMA table_info(market_bid_holds)")
                }
            if "bidder_account_id" not in hold_columns:
                self._execute(conn, "ALTER TABLE market_bid_holds ADD COLUMN bidder_account_id TEXT NOT NULL DEFAULT ''")
            insert = ("INSERT INTO market_meta(name,value) VALUES(?,?) ON CONFLICT(name) DO NOTHING")
            self._execute(conn, insert, ("trade", 800000000))

    def ensure_wallet(self, persona_id: int, observed_balance: int) -> int:
        """Create once from the FUT shard; never overwrite authoritative escrow."""
        with self.transaction() as conn:
            self._execute(
                conn,
                "INSERT INTO market_wallets(persona_id,balance,updated_at) VALUES(?,?,?) ON CONFLICT(persona_id) DO NOTHING",
                (int(persona_id), max(0, int(observed_balance)), _now()),
            )
            row = self._one(conn, "SELECT balance FROM market_wallets WHERE persona_id=?", (int(persona_id),))
            return int((row or {}).get("balance", 0))

    def set_wallet_observed(self, persona_id: int, balance: int) -> None:
        """Synchronize the FUT shard's currently spendable coin balance."""
        with self.transaction() as conn:
            self._execute(conn, "INSERT INTO market_wallets(persona_id,balance,updated_at) VALUES(?,?,?) ON CONFLICT(persona_id) DO UPDATE SET balance=excluded.balance,updated_at=excluded.updated_at", (int(persona_id), max(0, int(balance)), _now()))

    def wallet(self, persona_id: int) -> int:
        with self.transaction() as conn:
            row = self._one(conn, "SELECT balance FROM market_wallets WHERE persona_id=?", (int(persona_id),))
            return int((row or {}).get("balance", 0))

    def _next_trade(self, conn: Any) -> int:
        if self.postgres:
            row = self._one(conn, "UPDATE market_meta SET value=value+1 WHERE name=? RETURNING value", ("trade",))
            return int((row or {})["value"])
        self._execute(conn, "UPDATE market_meta SET value=value+1 WHERE name=?", ("trade",))
        row = self._one(conn, "SELECT value FROM market_meta WHERE name=?", ("trade",))
        return int((row or {})["value"])

    @staticmethod
    def _decode_listing(row: dict[str, Any] | None) -> dict[str, Any] | None:
        if row is None:
            return None
        result = dict(row)
        try:
            result["item_data"] = json.loads(result.pop("item_json"))
        except Exception:
            result["item_data"] = {}
        return result

    def list_item(self, *, seller_persona_id: int, seller_session_id: str,
                  seller_name: str, source_item_id: int, item: dict[str, Any],
                  seller_account_id: str = "", seller_club_id: int = 0,
                  starting_bid: int, buy_now_price: int, duration: int) -> dict[str, Any]:
        now = _now()
        pid, iid = int(seller_persona_id), int(source_item_id)
        resource = int(item.get("resourceId", item.get("assetId", 0)) or 0)
        with self.transaction() as conn:
            existing = self._one(conn, "SELECT * FROM market_items WHERE origin_persona_id=? AND origin_item_id=?", (pid, iid))
            if existing and (int(existing.get("current_owner_persona_id") or 0) != pid or str(existing.get("state")) not in ("club", "expired")):
                raise MarketError("ITEM_ALREADY_LISTED")
            item_uid = str(existing["item_uid"]) if existing else uuid.uuid4().hex
            if existing:
                self._execute(conn, "UPDATE market_items SET current_owner_persona_id=?,current_item_id=?,item_json=?,state='escrow',version=version+1,updated_at=? WHERE item_uid=?", (pid, iid, _item_json(item), now, item_uid))
            else:
                self._execute(conn, "INSERT INTO market_items(item_uid,origin_persona_id,origin_item_id,current_owner_persona_id,current_item_id,item_json,state,updated_at) VALUES(?,?,?,?,?,?,'escrow',?)", (item_uid, pid, iid, pid, iid, _item_json(item), now))
            trade_id = self._next_trade(conn)
            args = (
                trade_id, item_uid, seller_account_id or f"persona:{pid}", pid, int(seller_club_id),
                hashlib.sha256(seller_session_id.encode()).hexdigest(), seller_name,
                int(starting_bid), int(buy_now_price), now, now + int(duration), int(duration), resource,
                str(item.get("itemType", "player")).lower(), int(item.get("rating", 0) or 0),
                int(item.get("rareflag", 0) or 0), str(item.get("preferredPosition", "")).upper(),
                int(item.get("nation", 0) or 0), int(item.get("leagueId", 0) or 0),
                int(item.get("teamid", 0) or 0), int(item.get("assetId", 0) or 0),
                int(item.get("definitionId", resource) or resource),
            )
            self._execute(conn, "INSERT INTO market_listings(trade_id,item_uid,seller_account_id,seller_persona_id,seller_club_id,seller_session_id,seller_name,starting_bid,buy_now_price,created_at,expires_at,duration,status,resource_id,item_type,rating,rareflag,position,nation,league,team,asset_id,definition_id) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,'active',?,?,?,?,?,?,?,?,?,?)", args)
            row = self._one(conn, "SELECT l.*,i.item_json FROM market_listings l JOIN market_items i ON i.item_uid=l.item_uid WHERE l.trade_id=?", (trade_id,))
        return self._decode_listing(row) or {}

    def get(self, trade_id: int) -> dict[str, Any] | None:
        with self.transaction() as conn:
            row = self._one(conn, "SELECT l.*,i.item_json FROM market_listings l JOIN market_items i ON i.item_uid=l.item_uid WHERE l.trade_id=?", (int(trade_id),))
        return self._decode_listing(row)

    def search(self, persona_id: int, filters: dict[str, Any], *, start: int = 0, count: int = 16) -> tuple[list[dict[str, Any]], int]:
        clauses = ["l.status='active'", "l.expires_at>?", "l.seller_persona_id<>?"]
        args: list[Any] = [_now(), int(persona_id)]
        mapping = {
            "item_type": ("l.item_type=?", str), "position": ("l.position=?", str),
            "nation": ("l.nation=?", int), "league": ("l.league=?", int), "team": ("l.team=?", int),
            "definition_id": ("(l.definition_id=? OR l.resource_id=?)", int),
            "masked_def_id": ("(l.asset_id=? OR l.resource_id=?)", int),
            "rarity": ("l.rareflag=?", int),
        }
        for key, (clause, cast) in mapping.items():
            value = filters.get(key)
            if value not in (None, "", 0):
                value = cast(value)
                clauses.append(clause)
                args.extend([value, value] if clause.count("?") == 2 else [value])
        for key, column, op in (
            ("min_rating", "rating", ">="), ("max_rating", "rating", "<="),
            ("min_bid", "starting_bid", ">="), ("max_bid", "starting_bid", "<="),
            ("min_buy", "buy_now_price", ">="), ("max_buy", "buy_now_price", "<="),
        ):
            if int(filters.get(key, 0) or 0):
                clauses.append(f"l.{column}{op}?")
                args.append(int(filters[key]))
        level = str(filters.get("level", "")).lower()
        if level == "gold": clauses.append("l.rating>=75 AND l.rareflag<=1")
        elif level == "special": clauses.append("l.rareflag>1")
        elif level == "silver": clauses.append("l.rating BETWEEN 65 AND 74")
        elif level == "bronze": clauses.append("l.rating<=64")
        where = " AND ".join(clauses)
        sort_column = {
            "buynowprice": "l.buy_now_price", "buy": "l.buy_now_price",
            "currentbid": "l.current_bid", "bid": "l.current_bid",
            "rating": "l.rating", "ovr": "l.rating",
            "expires": "l.expires_at", "startprice": "l.starting_bid",
        }.get(str(filters.get("sort_by", "")).replace("_", "").lower(), "l.buy_now_price")
        direction = "DESC" if str(filters.get("sort_dir", "asc")).lower() == "desc" else "ASC"
        with self.transaction() as conn:
            total_row = self._one(conn, f"SELECT COUNT(*) AS value FROM market_listings l WHERE {where}", tuple(args))
            rows = self._many(conn, f"SELECT l.*,i.item_json FROM market_listings l JOIN market_items i ON i.item_uid=l.item_uid WHERE {where} ORDER BY {sort_column} {direction},l.expires_at,l.trade_id LIMIT ? OFFSET ?", tuple([*args, max(1, min(50, int(count))), max(0, int(start))]))
        return [self._decode_listing(row) or {} for row in rows], int((total_row or {}).get("value", 0))

    def by_seller(self, persona_id: int) -> list[dict[str, Any]]:
        with self.transaction() as conn:
            rows = self._many(conn, "SELECT l.*,i.item_json FROM market_listings l JOIN market_items i ON i.item_uid=l.item_uid WHERE l.seller_persona_id=? AND l.cleared_at IS NULL ORDER BY l.trade_id", (int(persona_id),))
        return [self._decode_listing(row) or {} for row in rows]

    def active_resource_ids(self, limit: int = 5000) -> list[int]:
        with self.transaction() as conn:
            rows = self._many(
                conn,
                "SELECT DISTINCT resource_id FROM market_listings WHERE status='active' AND expires_at>? ORDER BY resource_id LIMIT ?",
                (_now(), max(1, int(limit))),
            )
        return [int(row["resource_id"]) for row in rows]

    def watched(self, persona_id: int) -> list[dict[str, Any]]:
        with self.transaction() as conn:
            rows = self._many(conn, "SELECT l.*,i.item_json FROM market_watchlist w JOIN market_listings l ON l.trade_id=w.trade_id JOIN market_items i ON i.item_uid=l.item_uid WHERE w.persona_id=? AND l.cleared_at IS NULL ORDER BY l.trade_id", (int(persona_id),))
        return [self._decode_listing(row) or {} for row in rows]

    def watch(self, persona_id: int, trade_id: int, enabled: bool) -> None:
        with self.transaction() as conn:
            if enabled:
                self._execute(conn, "INSERT INTO market_watchlist(persona_id,trade_id,created_at) VALUES(?,?,?) ON CONFLICT(persona_id,trade_id) DO NOTHING", (int(persona_id), int(trade_id), _now()))
            else:
                self._execute(conn, "DELETE FROM market_watchlist WHERE persona_id=? AND trade_id=?", (int(persona_id), int(trade_id)))

    def _wallet_locked(self, conn: Any, persona_id: int) -> int:
        suffix = " FOR UPDATE" if self.postgres else ""
        row = self._one(conn, "SELECT balance FROM market_wallets WHERE persona_id=?" + suffix, (int(persona_id),))
        if row is None:
            raise MarketError("MARKET_WALLET_NOT_INITIALIZED")
        return int(row["balance"])

    def _ledger(self, conn: Any, persona_id: int, trade_id: int, delta: int, balance: int, reason: str) -> None:
        key = f"{trade_id}:{persona_id}:{reason}"
        self._execute(conn, "INSERT INTO market_ledger(entry_id,persona_id,trade_id,delta,balance_after,reason,created_at) VALUES(?,?,?,?,?,?,?) ON CONFLICT(entry_id) DO NOTHING", (key, int(persona_id), int(trade_id), int(delta), int(balance), reason, _now()))

    def offer(self, persona_id: int, trade_id: int, amount: int,
              buyer_account_id: str = "") -> dict[str, Any]:
        pid, trade_id, offered = int(persona_id), int(trade_id), int(amount)
        now = _now()
        with self.transaction() as conn:
            lock = " FOR UPDATE" if self.postgres else ""
            listing = self._one(conn, "SELECT * FROM market_listings WHERE trade_id=?" + lock, (trade_id,))
            if not listing: raise MarketError("AUCTION_NOT_FOUND")
            if int(listing["seller_persona_id"]) == pid: raise MarketError("CANNOT_BID_ON_OWN_AUCTION")
            if str(listing["status"]) != "active" or int(listing["expires_at"]) <= now: raise MarketError("AUCTION_EXPIRED")
            current = int(listing["current_bid"] or 0)
            start = int(listing["starting_bid"])
            increment = 50 if current < 1000 else 100 if current < 10000 else 250 if current < 50000 else 500
            minimum = start if current <= 0 else current + increment
            buy_now = int(listing["buy_now_price"])
            is_buy = buy_now > 0 and offered >= buy_now
            target = buy_now if is_buy else offered
            if target < minimum: raise MarketError("BID_TOO_LOW", minimum_bid=minimum)
            previous_bidder = int(listing["highest_bidder_persona_id"] or 0)
            previous = current if previous_bidder == pid else 0
            balance = self._wallet_locked(conn, pid)
            debit = target - previous
            if debit > balance: raise MarketError("INSUFFICIENT_CREDITS")
            new_balance = balance - debit
            self._execute(conn, "UPDATE market_wallets SET balance=?,updated_at=? WHERE persona_id=?", (new_balance, now, pid))
            self._ledger(conn, pid, trade_id, -debit, new_balance, "buy" if is_buy else "bid-hold")
            if previous_bidder and previous_bidder != pid:
                prior_balance = self._wallet_locked(conn, previous_bidder) + current
                self._execute(conn, "UPDATE market_wallets SET balance=?,updated_at=? WHERE persona_id=?", (prior_balance, now, previous_bidder))
                self._ledger(conn, previous_bidder, trade_id, current, prior_balance, "outbid-refund")
                self._execute(conn, "DELETE FROM market_bid_holds WHERE trade_id=? AND bidder_persona_id=?", (trade_id, previous_bidder))
                self._execute(conn, "INSERT INTO market_projection_jobs(job_id,trade_id,persona_id,kind,created_at,updated_at) VALUES(?,?,?,?,?,?) ON CONFLICT(job_id) DO UPDATE SET status='pending',updated_at=excluded.updated_at", (f"{trade_id}:sync-wallet:{previous_bidder}", trade_id, previous_bidder, "sync-wallet", now, now))
            bidder_account = buyer_account_id or f"persona:{pid}"
            self._execute(conn, "INSERT INTO market_bid_holds(trade_id,bidder_account_id,bidder_persona_id,amount,updated_at) VALUES(?,?,?,?,?) ON CONFLICT(trade_id,bidder_persona_id) DO UPDATE SET bidder_account_id=excluded.bidder_account_id,amount=excluded.amount,updated_at=excluded.updated_at", (trade_id, bidder_account, pid, target, now))
            self._execute(conn, "INSERT INTO market_projection_jobs(job_id,trade_id,persona_id,kind,created_at,updated_at) VALUES(?,?,?,?,?,?) ON CONFLICT(job_id) DO UPDATE SET status='pending',updated_at=excluded.updated_at", (f"{trade_id}:sync-wallet:{pid}", trade_id, pid, "sync-wallet", now, now))
            if is_buy:
                seller = int(listing["seller_persona_id"])
                seller_balance = self._wallet_locked(conn, seller)
                net = target - (target * 5 // 100)
                seller_balance += net
                self._execute(conn, "UPDATE market_wallets SET balance=?,updated_at=? WHERE persona_id=?", (seller_balance, now, seller))
                self._ledger(conn, seller, trade_id, net, seller_balance, "sale-net")
                self._execute(conn, "UPDATE market_listings SET current_bid=?,highest_bidder_account_id=?,highest_bidder_persona_id=?,buyer_account_id=?,buyer_persona_id=?,status='sold',coins_settled=?,expires_at=? WHERE trade_id=? AND status='active'", (target, bidder_account, pid, bidder_account, pid, True if self.postgres else 1, now, trade_id))
                self._execute(conn, "UPDATE market_items SET current_owner_persona_id=?,current_item_id=NULL,state='purchased',version=version+1,updated_at=? WHERE item_uid=?", (pid, now, str(listing["item_uid"])))
                self._execute(conn, "INSERT INTO market_projection_jobs(job_id,trade_id,persona_id,kind,created_at,updated_at) VALUES(?,?,?,?,?,?) ON CONFLICT(job_id) DO NOTHING", (f"{trade_id}:deliver", trade_id, pid, "deliver", now, now))
                self._execute(conn, "INSERT INTO market_projection_jobs(job_id,trade_id,persona_id,kind,created_at,updated_at) VALUES(?,?,?,?,?,?) ON CONFLICT(job_id) DO NOTHING", (f"{trade_id}:settle-seller", trade_id, seller, "settle-seller", now, now))
            else:
                self._execute(conn, "UPDATE market_listings SET current_bid=?,highest_bidder_account_id=?,highest_bidder_persona_id=? WHERE trade_id=?", (target, bidder_account, pid, trade_id))
            row = self._one(conn, "SELECT l.*,i.item_json FROM market_listings l JOIN market_items i ON i.item_uid=l.item_uid WHERE l.trade_id=?", (trade_id,))
        return self._decode_listing(row) or {}

    def expire_due(self, now: int | None = None, limit: int = 500) -> list[int]:
        stamp = int(now or _now())
        changed: list[int] = []
        with self.transaction() as conn:
            due = self._many(conn, "SELECT * FROM market_listings WHERE status='active' AND expires_at<=? ORDER BY expires_at LIMIT ?", (stamp, int(limit)))
            for listing in due:
                trade_id = int(listing["trade_id"])
                winner = int(listing["highest_bidder_persona_id"] or 0)
                if winner:
                    price, seller = int(listing["current_bid"]), int(listing["seller_persona_id"])
                    seller_balance = self._wallet_locked(conn, seller) + price - (price * 5 // 100)
                    self._execute(conn, "UPDATE market_wallets SET balance=?,updated_at=? WHERE persona_id=?", (seller_balance, stamp, seller))
                    self._ledger(conn, seller, trade_id, price - (price * 5 // 100), seller_balance, "sale-net")
                    self._execute(conn, "UPDATE market_listings SET status='sold',buyer_account_id=highest_bidder_account_id,buyer_persona_id=?,coins_settled=? WHERE trade_id=? AND status='active'", (winner, True if self.postgres else 1, trade_id))
                    self._execute(conn, "UPDATE market_items SET current_owner_persona_id=?,current_item_id=NULL,state='purchased',version=version+1,updated_at=? WHERE item_uid=?", (winner, stamp, str(listing["item_uid"])))
                    for persona, kind in ((winner, "deliver"), (seller, "settle-seller")):
                        self._execute(conn, "INSERT INTO market_projection_jobs(job_id,trade_id,persona_id,kind,created_at,updated_at) VALUES(?,?,?,?,?,?) ON CONFLICT(job_id) DO NOTHING", (f"{trade_id}:{kind}", trade_id, persona, kind, stamp, stamp))
                else:
                    self._execute(conn, "UPDATE market_listings SET status='expired' WHERE trade_id=? AND status='active'", (trade_id,))
                    self._execute(conn, "UPDATE market_items SET state='expired',version=version+1,updated_at=? WHERE item_uid=?", (stamp, str(listing["item_uid"])))
                changed.append(trade_id)
        return changed

    def relist(self, persona_id: int, trade_id: int, duration: int) -> dict[str, Any]:
        now = _now()
        with self.transaction() as conn:
            row = self._one(conn, "SELECT * FROM market_listings WHERE trade_id=?", (int(trade_id),))
            if not row or int(row["seller_persona_id"]) != int(persona_id): raise MarketError("AUCTION_NOT_FOUND")
            if str(row["status"]) != "expired": raise MarketError("AUCTION_NOT_RELISTABLE")
            self._execute(conn, "UPDATE market_listings SET status='active',current_bid=0,highest_bidder_account_id=NULL,highest_bidder_persona_id=NULL,buyer_account_id=NULL,buyer_persona_id=NULL,created_at=?,expires_at=?,duration=?,cleared_at=NULL WHERE trade_id=?", (now, now + int(duration), int(duration), int(trade_id)))
            self._execute(conn, "UPDATE market_items SET state='escrow',version=version+1,updated_at=? WHERE item_uid=?", (now, str(row["item_uid"])))
            result = self._one(conn, "SELECT l.*,i.item_json FROM market_listings l JOIN market_items i ON i.item_uid=l.item_uid WHERE l.trade_id=?", (int(trade_id),))
        return self._decode_listing(result) or {}

    def clear(self, persona_id: int, trade_id: int) -> dict[str, Any] | None:
        with self.transaction() as conn:
            row = self._one(conn, "SELECT l.*,i.item_json FROM market_listings l JOIN market_items i ON i.item_uid=l.item_uid WHERE l.trade_id=?", (int(trade_id),))
            if not row: return None
            pid, status = int(persona_id), str(row["status"])
            if pid not in (int(row["seller_persona_id"]), int(row.get("buyer_persona_id") or 0)):
                raise MarketError("AUCTION_NOT_OWNED")
            if status == "active": raise MarketError("AUCTION_STILL_ACTIVE")
            self._execute(conn, "UPDATE market_listings SET cleared_at=? WHERE trade_id=?", (_now(), int(trade_id)))
            if status == "expired" and pid == int(row["seller_persona_id"]):
                self._execute(conn, "UPDATE market_items SET state='club',version=version+1,updated_at=? WHERE item_uid=?", (_now(), str(row["item_uid"])))
        return self._decode_listing(row)

    def mark_projection_done(self, trade_id: int, persona_id: int, kind: str, *, item_id: int | None = None) -> None:
        with self.transaction() as conn:
            job_id = (f"{int(trade_id)}:sync-wallet:{int(persona_id)}"
                      if kind == "sync-wallet" else f"{int(trade_id)}:{kind}")
            self._execute(conn, "UPDATE market_projection_jobs SET status='done',updated_at=? WHERE job_id=?", (_now(), job_id))
            if item_id is not None:
                row = self._one(conn, "SELECT item_uid FROM market_listings WHERE trade_id=?", (int(trade_id),))
                if row:
                    self._execute(conn, "UPDATE market_items SET current_item_id=?,updated_at=? WHERE item_uid=? AND current_owner_persona_id=?", (int(item_id), _now(), str(row["item_uid"]), int(persona_id)))

    def pending_jobs(self, persona_id: int | None = None) -> list[dict[str, Any]]:
        with self.transaction() as conn:
            if persona_id is None:
                return self._many(conn, "SELECT * FROM market_projection_jobs WHERE status='pending' ORDER BY created_at")
            return self._many(conn, "SELECT * FROM market_projection_jobs WHERE status='pending' AND persona_id=? ORDER BY created_at", (int(persona_id),))

    def remove_legacy_synthetic_rows(self, player_db_paths: list[Path]) -> int:
        """Delete CPU rows only; user listings and every club item are preserved."""
        removed = 0
        for path in player_db_paths:
            if not path.exists():
                continue
            conn = sqlite3.connect(path)
            try:
                for table in ("club_auctions", "auctions"):      # FIFA 21 layout, or a file not opened since 3.0.20
                    try:
                        cur = conn.execute(f"DELETE FROM {table} WHERE lower(seller_type) IN ('cpu','bot','system','fake')")
                    except sqlite3.OperationalError:
                        continue
                    removed += max(0, int(cur.rowcount))
                conn.commit()
            finally:
                conn.close()
        return removed
