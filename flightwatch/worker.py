from __future__ import annotations

import argparse
import smtplib
import sys
from datetime import datetime
from email.message import EmailMessage
from pathlib import Path

from .core import Candidate, State, Verified, load_config, require_env
from .providers import ProviderError, QuotaExceeded, discover, verify


def describe_stops(count: int | None) -> str:
    return "unknown" if count is None else str(count)


def digest(verified: list[Verified], unverified: list[Candidate], errors: list[str]) -> str:
    lines = [
        "FlightWatch - fare observations, not bookings",
        "Prices and availability may change. Checked baggage, travel taxes and other fees may be extra.",
        "",
        "CHECKED ROUND-TRIP OFFERS",
    ]
    if not verified:
        lines.append("None.")
    for offer in verified:
        c = offer.candidate
        lines.append(f"\n{c.destination}: PHP {offer.price} (SerpApi; checked {offer.observed})")
        for label, segments in (("Outbound", offer.outbound), ("Return", offer.inbound)):
            lines.append(f"  {label}: {len(segments) - 1} stop(s)")
            for segment in segments:
                dep, arr = segment["departure_airport"], segment["arrival_airport"]
                lines.append(f"    {segment['flight_number']}: {dep['id']} {dep['time']} -> {arr['id']} {arr['time']}")
        lines.append(f"  Search link (cached lead, not necessarily this offer): {c.link or 'unavailable'}")
    lines.extend(["", "UNVERIFIED CACHED LEADS - dates, fare, stay and availability may not match"])
    if not unverified:
        lines.append("None.")
    for c in unverified:
        lines.append(
            f"\nMNL -> {c.destination}: PHP {c.price}; outbound {c.departure}, return {c.returning}; "
            f"stops {describe_stops(c.outbound_stops)}/{describe_stops(c.return_stops)}"
        )
        lines.append(f"  Travelpayouts cached result retrieved {c.observed}; original fare age unknown.")
        lines.append("  Destination arrival date, stay duration, cabin and final fees are unverified.")
        lines.append(f"  Search link: {c.link or 'unavailable'}")
    if errors:
        lines.extend(["", "SEARCH WARNINGS", *[f"- {error}" for error in errors]])
    return "\n".join(lines)


def send_email(config: dict, body: str) -> None:
    username = require_env(config["smtp_username_env"])
    password = require_env(config["smtp_password_env"])
    sender = require_env(config["email_from_env"])
    recipient = require_env(config["email_to_env"])
    message = EmailMessage()
    message["From"] = sender
    message["To"] = recipient
    message["Subject"] = "FlightWatch: flight leads and search status"
    message.set_content(body)
    smtp_type = smtplib.SMTP_SSL if config["smtp_security"] == "ssl" else smtplib.SMTP
    with smtp_type(config["smtp_host"], config["smtp_port"], timeout=30) as smtp:
        if config["smtp_security"] == "starttls":
            smtp.starttls()
        smtp.login(username, password)
        refused = smtp.send_message(message)
        if refused:
            raise smtplib.SMTPException("SMTP server refused a recipient")


def run(config: dict, state: State, now: datetime) -> int:
    token = require_env(config["travelpayouts_token_env"])
    for key in ("smtp_username_env", "smtp_password_env", "email_from_env", "email_to_env"):
        require_env(config[key])
    candidates, errors = discover(config, token, now)
    try:
        api_key = require_env(config["serpapi_key_env"])
    except ValueError:
        api_key = None
        errors.append("SerpApi key missing; all leads remain unverified")
    candidates.sort(key=lambda c: (
        state.checked_at(c.key), c.destination not in config["priority_destinations"],
        c.price, c.departure, c.destination,
    ))
    verified = []
    unverified = []
    quota_exhausted = False
    for candidate in candidates:
        offers = []
        if api_key and not quota_exhausted:
            try:
                offers = verify(candidate, config, api_key, state, now)
                state.mark_checked(candidate.key, now)
            except QuotaExceeded as exc:
                quota_exhausted = True
                errors.append(str(exc))
            except ProviderError as exc:
                errors.append(f"SerpApi {candidate.destination} {candidate.departure}: {exc}")
                api_key = None
        if offers:
            verified.extend(offers)
        else:
            unverified.append(candidate)

    verified = [offer for offer in verified if state.should_alert(offer.key, offer.price, now, config)]
    unverified = [c for c in unverified if state.should_alert(f"cached:{c.key}", c.price, now, config)]
    if verified or unverified or errors:
        send_email(config, digest(verified, unverified, errors))
        sent = [(offer.key, offer.price) for offer in verified]
        sent.extend((f"cached:{c.key}", c.price) for c in unverified)
        state.mark_sent(sent, now)
        print(f"Digest accepted by SMTP: {len(verified)} checked offer(s), {len(unverified)} cached lead(s), {len(errors)} warning(s).")
    else:
        print("No new matching leads or search warnings.")
    return 1 if errors else 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Search flight leads and email a digest.")
    parser.add_argument("--config", type=Path, default=Path("config.json"))
    args = parser.parse_args()
    try:
        config = load_config(args.config)
        db_path = Path(config["database"])
        if not db_path.is_absolute():
            db_path = args.config.resolve().parent / db_path
        state = State(db_path)
        try:
            return run(config, state, datetime.now().astimezone())
        finally:
            state.close()
    except (ValueError, KeyError, OSError, smtplib.SMTPException) as exc:
        print(f"FlightWatch failed: {type(exc).__name__}: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
