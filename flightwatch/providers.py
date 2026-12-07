from __future__ import annotations

import json
from datetime import date, datetime
from urllib.error import HTTPError, URLError
from urllib.parse import urlencode
from urllib.request import Request, urlopen

from .core import Candidate, State, Verified, add_months, candidate_from_data, validate_round_trip


class ProviderError(Exception):
    pass


class QuotaExceeded(ProviderError):
    pass


def get_json(url: str, params: dict, headers: dict | None = None) -> dict:
    request = Request(f"{url}?{urlencode(params)}", headers=headers or {})
    try:
        with urlopen(request, timeout=30) as response:
            data = json.load(response)
    except HTTPError as exc:
        raise ProviderError(f"HTTP {exc.code}") from exc
    except (URLError, TimeoutError, OSError) as exc:
        raise ProviderError(f"network error ({type(exc).__name__})") from exc
    except (ValueError, UnicodeError) as exc:
        raise ProviderError("invalid JSON response") from exc
    if not isinstance(data, dict):
        raise ProviderError("unexpected response format")
    return data


def discover(config: dict, token: str, now: datetime) -> tuple[list[Candidate], list[str]]:
    today = now.date()
    last = add_months(today, config["months_ahead"])
    month = today.replace(day=1)
    candidates: dict[str, Candidate] = {}
    errors = []
    while month <= last:
        for destination in config["destinations"]:
            for page in range(1, 11):
                params = {
                    "origin": config["origin"], "destination": destination,
                    "departure_at": month.strftime("%Y-%m"), "one_way": "false",
                    "currency": "php", "sorting": "price", "limit": 1000, "page": page,
                }
                try:
                    response = get_json(
                        "https://api.travelpayouts.com/aviasales/v3/prices_for_dates",
                        params, {"X-Access-Token": token},
                    )
                    if response.get("success") is not True or not isinstance(response.get("data"), list):
                        raise ProviderError("API rejected request or returned an invalid response")
                    results = response["data"]
                    invalid = 0
                    for data in results:
                        try:
                            candidate = candidate_from_data(data, config, today, now.isoformat())
                        except ValueError:
                            invalid += 1
                            continue
                        if candidate and (candidate.key not in candidates or
                                          candidate.price < candidates[candidate.key].price):
                            candidates[candidate.key] = candidate
                    if invalid:
                        errors.append(f"Travelpayouts {destination} {month:%Y-%m}: {invalid} invalid results")
                    if len(results) < 1000:
                        break
                except ProviderError as exc:
                    errors.append(f"Travelpayouts {destination} {month:%Y-%m}: {exc}")
                    break
            else:
                errors.append(f"Travelpayouts {destination} {month:%Y-%m}: pagination limit reached")
        month = add_months(month, 1)
    return list(candidates.values()), errors


def search_flights(config: dict, api_key: str, state: State, now: datetime, params: dict) -> dict:
    if not state.reserve_search(now.date(), config["daily_search_limit"], config["monthly_search_limit"]):
        raise QuotaExceeded("SerpApi daily, calendar-month or rolling 31-day request cap reached")
    query = {
        "engine": "google_flights", "api_key": api_key, "type": "1",
        "currency": "PHP", "gl": "ph", "hl": "en", "travel_class": "1",
        "adults": "1", "sort_by": "2",
    }
    query.update(params)
    response = get_json("https://serpapi.com/search", query)
    if "error" in response:
        raise ProviderError("SerpApi rejected the search; check account and quota")
    return response


def flights(response: dict) -> list[dict]:
    if "best_flights" not in response and "other_flights" not in response:
        raise ProviderError("SerpApi returned no flight lists; search result is incomplete")
    result = []
    for key in ("best_flights", "other_flights"):
        items = response.get(key, [])
        if not isinstance(items, list) or not all(isinstance(item, dict) for item in items):
            raise ProviderError(f"SerpApi returned invalid {key}")
        result.extend(items)
    return result


def verify(candidate: Candidate, config: dict, api_key: str, state: State,
           now: datetime) -> list[Verified]:
    params = {
        "departure_id": config["origin"], "arrival_id": candidate.destination,
        "outbound_date": candidate.departure.isoformat(),
        "return_date": candidate.returning.isoformat(),
    }
    departures = flights(search_flights(config, api_key, state, now, params))
    verified = []
    for outbound in departures:
        token = outbound.get("departure_token")
        if not isinstance(token, str) or not token:
            continue
        response = search_flights(config, api_key, state, now, {**params, "departure_token": token})
        for inbound in flights(response):
            booking_token = inbound.get("booking_token")
            if not isinstance(booking_token, str) or not booking_token:
                continue
            booking = search_flights(config, api_key, state, now, {**params, "booking_token": booking_token})
            selected = booking.get("selected_flights")
            options = booking.get("booking_options")
            if (not isinstance(selected, list) or len(selected) != 2 or
                not all(isinstance(item, dict) for item in selected) or not isinstance(options, list)):
                raise ProviderError("SerpApi booking response lacks selected flights or booking options")
            for option in options:
                if not isinstance(option, dict):
                    raise ProviderError("SerpApi returned an invalid booking option")
                together = option.get("together")
                if not isinstance(together, dict) or "price" not in together:
                    continue
                try:
                    offer = validate_round_trip(
                        candidate, selected[0], {**selected[1], "price": together["price"]},
                        config, now.isoformat(),
                    )
                except ValueError as exc:
                    raise ProviderError(str(exc)) from exc
                if offer:
                    verified.append(offer)
            break
        break
    return verified
