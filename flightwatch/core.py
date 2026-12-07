from __future__ import annotations

import calendar
import json
import os
import sqlite3
from dataclasses import dataclass
from datetime import date, datetime, timedelta
from decimal import Decimal, InvalidOperation
from pathlib import Path
from urllib.parse import urljoin, urlsplit


@dataclass(frozen=True)
class Candidate:
    destination: str
    departure: date
    returning: date
    price: Decimal
    outbound_stops: int | None
    return_stops: int | None
    link: str
    observed: str

    @property
    def key(self) -> str:
        return f"{self.destination}:{self.departure}:{self.returning}"


@dataclass(frozen=True)
class Verified:
    candidate: Candidate
    price: Decimal
    outbound: tuple[dict, ...]
    inbound: tuple[dict, ...]
    observed: str

    @property
    def key(self) -> str:
        segments = self.outbound + self.inbound
        ids = "|".join(
            f"{s['flight_number']}:{s['departure_airport']['time']}" for s in segments
        )
        return f"verified:{self.candidate.key}:{ids}"


def load_config(path: Path) -> dict:
    with path.open(encoding="utf-8") as file:
        config = json.load(file)
    for key in ("maximum_php", "months_ahead", "daily_search_limit",
                "monthly_search_limit", "resend_after_days"):
        if not isinstance(config.get(key), int) or isinstance(config[key], bool) or config[key] <= 0:
            raise ValueError(f"{key} must be a positive integer")
    for key in ("minimum_stay_days", "maximum_stay_days", "max_stops", "price_drop_php"):
        if not isinstance(config.get(key), int) or isinstance(config[key], bool) or config[key] < 0:
            raise ValueError(f"{key} must be a non-negative integer")
    if config["minimum_stay_days"] > config["maximum_stay_days"]:
        raise ValueError("minimum_stay_days cannot exceed maximum_stay_days")
    if config["daily_search_limit"] > 7 or config["monthly_search_limit"] > 200:
        raise ValueError("free-tier safety limits are at most 7 daily and 200 monthly")
    for key in ("origin", "database", "smtp_host", "smtp_username_env", "smtp_password_env",
                "email_from_env", "email_to_env", "travelpayouts_token_env", "serpapi_key_env"):
        if not isinstance(config.get(key), str) or not config[key]:
            raise ValueError(f"{key} must be a non-empty string")
    for key in ("destinations", "priority_destinations"):
        if not isinstance(config.get(key), list) or not all(
            isinstance(value, str) and len(value) == 3 and value.isascii() and value.isupper()
            for value in config[key]
        ):
            raise ValueError(f"{key} must be a list of uppercase airport codes")
    if not config["destinations"] or not set(config["priority_destinations"]).issubset(config["destinations"]):
        raise ValueError("destinations must be nonempty and contain all priority destinations")
    if len(config["origin"]) != 3 or not config["origin"].isascii() or not config["origin"].isupper():
        raise ValueError("origin must be an uppercase airport code")
    if config.get("smtp_security") not in ("starttls", "ssl"):
        raise ValueError("smtp_security must be starttls or ssl")
    if not isinstance(config.get("smtp_port"), int) or not 1 <= config["smtp_port"] <= 65535:
        raise ValueError("smtp_port must be a valid port")
    return config


def require_env(name: str) -> str:
    value = os.environ.get(name)
    if not value:
        raise ValueError(f"Required environment variable {name} is not set")
    return value


def add_months(day: date, months: int) -> date:
    month = day.month - 1 + months
    year = day.year + month // 12
    month = month % 12 + 1
    return date(year, month, min(day.day, calendar.monthrange(year, month)[1]))


def money(value: object) -> Decimal:
    if isinstance(value, bool):
        raise ValueError("invalid price")
    try:
        amount = Decimal(str(value))
    except InvalidOperation as exc:
        raise ValueError("invalid price") from exc
    if not amount.is_finite() or amount < 0:
        raise ValueError("invalid price")
    return amount


def candidate_from_data(data: dict, config: dict, today: date, observed: str) -> Candidate | None:
    try:
        destination = data["destination_airport"]
        if data["origin_airport"] != config["origin"] or destination not in config["destinations"]:
            return None
        departure = datetime.fromisoformat(data["departure_at"].replace("Z", "+00:00")).date()
        returning = datetime.fromisoformat(data["return_at"].replace("Z", "+00:00")).date()
        price = money(data["price"])
        if str(data.get("currency", "PHP")).upper() != "PHP":
            raise ValueError("discovery returned a non-PHP price")
        if not today <= departure <= add_months(today, config["months_ahead"]):
            return None
        if returning <= departure or price > config["maximum_php"]:
            return None
        stops = []
        for field in ("transfers", "return_transfers"):
            value = data.get(field)
            if value is not None and (not isinstance(value, int) or isinstance(value, bool) or value < 0):
                raise ValueError(f"invalid {field}")
            if value is not None and value > config["max_stops"]:
                return None
            stops.append(value)
        link = data.get("link", "")
        if not isinstance(link, str):
            raise ValueError("invalid discovery link")
        if link:
            link = urljoin("https://www.aviasales.com", link)
            parsed = urlsplit(link)
            if parsed.scheme != "https" or parsed.hostname != "www.aviasales.com":
                raise ValueError("unexpected discovery link host")
        return Candidate(destination, departure, returning, price, stops[0], stops[1], link, observed)
    except (KeyError, TypeError, ValueError) as exc:
        raise ValueError(f"invalid discovery result: {exc}") from exc


def validate_round_trip(candidate: Candidate, outbound: dict, inbound: dict, config: dict,
                        observed: str) -> Verified | None:
    try:
        if inbound.get("type") != "Round trip":
            return None
        out = tuple(outbound["flights"])
        back = tuple(inbound["flights"])
        if not out or not back or len(out) - 1 > config["max_stops"] or len(back) - 1 > config["max_stops"]:
            return None
        for segments, start, end in ((out, config["origin"], candidate.destination),
                                     (back, candidate.destination, config["origin"])):
            if segments[0]["departure_airport"]["id"] != start or segments[-1]["arrival_airport"]["id"] != end:
                return None
            for segment in segments:
                if not segment["flight_number"] or segment.get("travel_class", "").lower() != "economy":
                    return None
                datetime.fromisoformat(segment["departure_airport"]["time"])
                datetime.fromisoformat(segment["arrival_airport"]["time"])
            for first, second in zip(segments, segments[1:]):
                if first["arrival_airport"]["id"] != second["departure_airport"]["id"]:
                    return None
        arrival = datetime.fromisoformat(out[-1]["arrival_airport"]["time"])
        departure_back = datetime.fromisoformat(back[0]["departure_airport"]["time"])
        if datetime.fromisoformat(out[0]["departure_airport"]["time"]).date() != candidate.departure:
            return None
        if departure_back.date() != candidate.returning:
            return None
        stay = (departure_back.date() - arrival.date()).days
        if not config["minimum_stay_days"] <= stay <= config["maximum_stay_days"]:
            return None
        price = money(inbound["price"])
        if price > config["maximum_php"]:
            return None
        return Verified(candidate, price, out, back, observed)
    except (KeyError, TypeError, ValueError, AttributeError) as exc:
        raise ValueError(f"invalid verification itinerary: {exc}") from exc


class State:
    def __init__(self, path: Path):
        self.db = sqlite3.connect(path, timeout=30)
        self.db.executescript("""
            CREATE TABLE IF NOT EXISTS searches (day TEXT NOT NULL);
            CREATE INDEX IF NOT EXISTS searches_day ON searches(day);
            CREATE TABLE IF NOT EXISTS checks (key TEXT PRIMARY KEY, checked_at TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS alerts (
                key TEXT PRIMARY KEY, price TEXT NOT NULL, sent_at TEXT NOT NULL
            );
        """)

    def close(self) -> None:
        self.db.close()

    def reserve_search(self, today: date, daily: int, monthly: int) -> bool:
        day = today.isoformat()
        self.db.execute("BEGIN IMMEDIATE")
        try:
            daily_count = self.db.execute("SELECT COUNT(*) FROM searches WHERE day = ?", (day,)).fetchone()[0]
            monthly_count = self.db.execute(
                "SELECT COUNT(*) FROM searches WHERE substr(day, 1, 7) = ?", (day[:7],)
            ).fetchone()[0]
            rolling_count = self.db.execute(
                "SELECT COUNT(*) FROM searches WHERE day >= ? AND day <= ?",
                ((today - timedelta(days=30)).isoformat(), day),
            ).fetchone()[0]
            if daily_count >= daily or monthly_count >= monthly or rolling_count >= monthly:
                self.db.rollback()
                return False
            self.db.execute("INSERT INTO searches(day) VALUES (?)", (day,))
            self.db.commit()
            return True
        except Exception:
            self.db.rollback()
            raise

    def checked_at(self, key: str) -> str:
        row = self.db.execute("SELECT checked_at FROM checks WHERE key = ?", (key,)).fetchone()
        return row[0] if row else ""

    def mark_checked(self, key: str, now: datetime) -> None:
        with self.db:
            self.db.execute("INSERT OR REPLACE INTO checks VALUES (?, ?)", (key, now.isoformat()))

    def should_alert(self, key: str, price: Decimal, now: datetime, config: dict) -> bool:
        row = self.db.execute("SELECT price, sent_at FROM alerts WHERE key = ?", (key,)).fetchone()
        if row is None:
            return True
        old_price = money(row[0])
        last_sent = datetime.fromisoformat(row[1])
        return (price < old_price and old_price - price >= config["price_drop_php"]) or (
            now - last_sent >= timedelta(days=config["resend_after_days"])
        )

    def mark_sent(self, items: list[tuple[str, Decimal]], now: datetime) -> None:
        with self.db:
            self.db.executemany("INSERT OR REPLACE INTO alerts VALUES (?, ?, ?)",
                                [(key, str(price), now.isoformat()) for key, price in items])
