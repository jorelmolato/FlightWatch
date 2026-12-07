import copy
import os
import smtplib
import tempfile
import unittest
from datetime import date, datetime, timedelta, timezone
from decimal import Decimal
from pathlib import Path
from unittest.mock import patch

from flightwatch.core import State, candidate_from_data, load_config, validate_round_trip
from flightwatch.providers import ProviderError, QuotaExceeded, flights, search_flights
from flightwatch.worker import run


ROOT = Path(__file__).resolve().parents[1]
NOW = datetime(2026, 12, 7, 9, tzinfo=timezone(timedelta(hours=8)))


def cached():
    return {
        "origin_airport": "MNL", "destination_airport": "NRT", "price": 14000,
        "currency": "PHP", "departure_at": "2027-01-05T23:00:00+08:00",
        "return_at": "2027-01-09T08:00:00+09:00", "transfers": 0,
        "return_transfers": 1, "link": "/search/example",
    }


def segment(number, origin, destination, depart, arrive):
    return {
        "flight_number": number, "travel_class": "Economy",
        "departure_airport": {"id": origin, "time": depart},
        "arrival_airport": {"id": destination, "time": arrive},
    }


def outbound():
    return {
        "departure_token": "fixture",
        "flights": [segment("AB 1", "MNL", "NRT", "2027-01-05 23:00", "2027-01-06 04:00")],
    }


def inbound():
    return {
        "type": "Round trip", "price": 14500, "booking_token": "fixture-booking",
        "flights": [segment("AB 2", "NRT", "MNL", "2027-01-09 08:00", "2027-01-09 12:00")],
    }


class FilteringTests(unittest.TestCase):
    def setUp(self):
        self.config = load_config(ROOT / "config.example.json")
        self.candidate = candidate_from_data(cached(), self.config, NOW.date(), NOW.isoformat())
        self.assertIsNotNone(self.candidate)

    def test_arrival_local_calendar_day_controls_stay(self):
        result = validate_round_trip(self.candidate, outbound(), inbound(), self.config, NOW.isoformat())
        self.assertIsNotNone(result)
        too_short = copy.deepcopy(inbound())
        too_short["flights"][0]["departure_airport"]["time"] = "2027-01-08 08:00"
        changed = copy.deepcopy(cached())
        changed["return_at"] = "2027-01-08T08:00:00+09:00"
        candidate = candidate_from_data(changed, self.config, NOW.date(), NOW.isoformat())
        self.assertIsNone(validate_round_trip(candidate, outbound(), too_short, self.config, NOW.isoformat()))

    def test_verification_requires_complete_round_trip_and_budget(self):
        partial = copy.deepcopy(inbound())
        partial.pop("type")
        self.assertIsNone(validate_round_trip(self.candidate, outbound(), partial, self.config, NOW.isoformat()))
        expensive = copy.deepcopy(inbound())
        expensive["price"] = 15001
        self.assertIsNone(validate_round_trip(self.candidate, outbound(), expensive, self.config, NOW.isoformat()))
        wrong_airport = copy.deepcopy(inbound())
        wrong_airport["flights"][0]["departure_airport"]["id"] = "HND"
        self.assertIsNone(validate_round_trip(self.candidate, outbound(), wrong_airport, self.config, NOW.isoformat()))

    def test_fourteen_day_boundary_and_excess_connections(self):
        data = cached()
        data["return_at"] = "2027-01-20T08:00:00+09:00"
        candidate = candidate_from_data(data, self.config, NOW.date(), NOW.isoformat())
        back = inbound()
        back["flights"][0]["departure_airport"]["time"] = "2027-01-20 08:00"
        self.assertIsNotNone(validate_round_trip(candidate, outbound(), back, self.config, NOW.isoformat()))
        data["return_at"] = "2027-01-21T08:00:00+09:00"
        candidate = candidate_from_data(data, self.config, NOW.date(), NOW.isoformat())
        back["flights"][0]["departure_airport"]["time"] = "2027-01-21 08:00"
        self.assertIsNone(validate_round_trip(candidate, outbound(), back, self.config, NOW.isoformat()))
        back = inbound()
        back["flights"] *= 3
        self.assertIsNone(validate_round_trip(self.candidate, outbound(), back, self.config, NOW.isoformat()))

    def test_discovery_rejects_non_php_and_excess_stops(self):
        item = cached()
        item["currency"] = "USD"
        with self.assertRaisesRegex(ValueError, "non-PHP"):
            candidate_from_data(item, self.config, NOW.date(), NOW.isoformat())
        item["currency"] = "PHP"
        item["return_transfers"] = 2
        self.assertIsNone(candidate_from_data(item, self.config, NOW.date(), NOW.isoformat()))
        item["return_transfers"] = None
        self.assertIsNone(candidate_from_data(item, self.config, NOW.date(), NOW.isoformat()).return_stops)

    def test_incomplete_response_is_an_error(self):
        with self.assertRaises(ProviderError):
            flights({"search_metadata": {"status": "Success"}})


class StateTests(unittest.TestCase):
    def test_quota_persists_across_restarts_and_counts_followups(self):
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "state.sqlite3"
            state = State(path)
            for _ in range(7):
                self.assertTrue(state.reserve_search(NOW.date(), 7, 200))
            state.close()
            state = State(path)
            self.assertFalse(state.reserve_search(NOW.date(), 7, 200))
            self.assertTrue(state.reserve_search(NOW.date() + timedelta(days=1), 7, 200))
            state.close()

    def test_monthly_cap_and_dedup(self):
        state = State(Path(":memory:"))
        for day in range(2, 6):
            self.assertTrue(state.reserve_search(date(2026, 12, day), 7, 4))
        self.assertFalse(state.reserve_search(date(2026, 12, 6), 7, 4))
        self.assertFalse(state.reserve_search(date(2027, 1, 1), 7, 4))
        self.assertTrue(state.reserve_search(date(2027, 1, 6), 7, 4))
        config = load_config(ROOT / "config.example.json")
        state.mark_sent([("a", Decimal("14500"))], NOW)
        self.assertFalse(state.should_alert("a", Decimal("14400"), NOW, config))
        self.assertTrue(state.should_alert("a", Decimal("14000"), NOW, config))
        self.assertTrue(state.should_alert("a", Decimal("14500"), NOW + timedelta(days=7), config))
        state.close()

    def test_search_reserves_before_request(self):
        state = State(Path(":memory:"))
        config = load_config(ROOT / "config.example.json")
        config["daily_search_limit"] = 1
        with patch("flightwatch.providers.get_json", side_effect=ProviderError("failure")):
            with self.assertRaises(ProviderError):
                search_flights(config, "test-key", state, NOW, {})
        with self.assertRaises(QuotaExceeded):
            search_flights(config, "test-key", state, NOW, {})
        state.close()


class WorkerTests(unittest.TestCase):
    def setUp(self):
        self.config = load_config(ROOT / "config.example.json")
        self.config["destinations"] = ["NRT"]
        self.config["priority_destinations"] = ["NRT"]
        self.state = State(Path(":memory:"))
        self.env = {
            "FLIGHTWATCH_TRAVELPAYOUTS_TOKEN": "fixture",
            "FLIGHTWATCH_SERPAPI_KEY": "fixture",
            "FLIGHTWATCH_SMTP_USERNAME": "fixture",
            "FLIGHTWATCH_SMTP_PASSWORD": "fixture",
            "FLIGHTWATCH_EMAIL_FROM": "from@example.test",
            "FLIGHTWATCH_EMAIL_TO": "to@example.test",
        }

    def tearDown(self):
        self.state.close()

    def response(self, url, params, headers=None):
        if "travelpayouts" in url:
            return {"success": True, "data": [cached()] if params["departure_at"] == "2027-01" else []}
        if "booking_token" in params:
            return {"selected_flights": [outbound(), inbound()],
                    "booking_options": [{"together": {"price": 14500}}]}
        if "departure_token" in params:
            return {"best_flights": [inbound()]}
        return {"best_flights": [outbound()]}

    def test_mocked_end_to_end_and_dedup(self):
        with patch.dict(os.environ, self.env), \
             patch("flightwatch.providers.get_json", side_effect=self.response), \
             patch("flightwatch.worker.send_email") as send:
            self.assertEqual(run(self.config, self.state, NOW), 0)
            self.assertEqual(send.call_count, 1)
            body = send.call_args.args[1]
            self.assertIn("PHP 14500", body)
            self.assertIn("AB 1", body)
            self.assertEqual(run(self.config, self.state, NOW + timedelta(days=1)), 0)
            self.assertEqual(send.call_count, 1)

    def test_smtp_failure_does_not_mark_alert_sent(self):
        with patch.dict(os.environ, self.env), \
             patch("flightwatch.providers.get_json", side_effect=self.response), \
             patch("flightwatch.worker.send_email", side_effect=smtplib.SMTPException("failure")):
            with self.assertRaises(smtplib.SMTPException):
                run(self.config, self.state, NOW)
        self.assertEqual(self.state.db.execute("SELECT COUNT(*) FROM alerts").fetchone()[0], 0)

    def test_no_verification_key_yields_labeled_lead_and_warning(self):
        env = self.env.copy()
        env.pop("FLIGHTWATCH_SERPAPI_KEY")
        with patch.dict(os.environ, env, clear=True), \
             patch("flightwatch.providers.get_json", side_effect=self.response), \
             patch("flightwatch.worker.send_email") as send:
            self.assertEqual(run(self.config, self.state, NOW), 1)
            body = send.call_args.args[1]
            self.assertIn("UNVERIFIED CACHED LEADS", body)
            self.assertIn("stay duration", body)
            self.assertIn("SerpApi key missing", body)

    def test_quota_exhausted_during_followup_keeps_lead_unverified(self):
        self.config["daily_search_limit"] = 1
        with patch.dict(os.environ, self.env), \
             patch("flightwatch.providers.get_json", side_effect=self.response), \
             patch("flightwatch.worker.send_email") as send:
            self.assertEqual(run(self.config, self.state, NOW), 1)
            body = send.call_args.args[1]
            self.assertIn("UNVERIFIED CACHED LEADS", body)
            self.assertIn("request cap reached", body)
            self.assertNotIn("AB 1", body)

    def test_booking_total_not_return_leg_price_controls_budget(self):
        def response(url, params, headers=None):
            data = self.response(url, params, headers)
            if "booking_token" in params:
                data["booking_options"][0]["together"]["price"] = 16000
            return data

        with patch.dict(os.environ, self.env), \
             patch("flightwatch.providers.get_json", side_effect=response), \
             patch("flightwatch.worker.send_email") as send:
            self.assertEqual(run(self.config, self.state, NOW), 0)
            body = send.call_args.args[1]
            self.assertIn("UNVERIFIED CACHED LEADS", body)
            self.assertNotIn("AB 1", body)

    def test_missing_together_booking_does_not_confirm_fare(self):
        def response(url, params, headers=None):
            data = self.response(url, params, headers)
            if "booking_token" in params:
                data["booking_options"] = [{"separate": [{"price": 1000}]}]
            return data

        with patch.dict(os.environ, self.env), \
             patch("flightwatch.providers.get_json", side_effect=response), \
             patch("flightwatch.worker.send_email") as send:
            self.assertEqual(run(self.config, self.state, NOW), 0)
            self.assertNotIn("AB 1", send.call_args.args[1])


if __name__ == "__main__":
    unittest.main()
