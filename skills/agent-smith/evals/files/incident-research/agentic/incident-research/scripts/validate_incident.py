"""Validate the endpoint responses collected for one or more incidents.

Usage: python validate_incident.py <working-directory> [<working-directory> ...]
"""

import datetime
import json
import os
import sys
import time

MAX_ATTEMPTS = 4
BACKOFF_SECONDS = 0.05

# Parsed payloads by endpoint name, reused by every check below.
_CACHE = {}
# Every problem found so far.
_ERRORS = []
# Read attempts by endpoint name.
_ATTEMPTS = {}

SCHEMAS = {
    "identity": {
        "collection": "items",
        "fields": {
            "service_id": {
                "label": "service id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "team": {
                "label": "team",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "tier": {
                "label": "tier",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "region": {
                "label": "region",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "repository": {
                "label": "repository",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "owner_email": {
                "label": "owner email",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "cost_center": {
                "label": "cost center",
                "type": "string",
                "required": False,
                "max_length": 200,
            },
            "created_at": {
                "label": "created at",
                "type": "timestamp",
                "required": True,
            },
            "description": {
                "label": "description",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "deployments": {
        "collection": "items",
        "fields": {
            "deployment_id": {
                "label": "deployment id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "version": {
                "label": "version",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "environment": {
                "label": "environment",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "started_at": {
                "label": "started at",
                "type": "timestamp",
                "required": True,
            },
            "finished_at": {
                "label": "finished at",
                "type": "timestamp",
                "required": False,
            },
            "outcome": {
                "label": "outcome",
                "type": "string",
                "required": True,
                "values": ["succeeded", "failed", "rolled_back"],
            },
            "initiator": {
                "label": "initiator",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "commit_sha": {
                "label": "commit sha",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "notes": {
                "label": "notes",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "alerts": {
        "collection": "items",
        "fields": {
            "alert_id": {
                "label": "alert id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "rule": {
                "label": "rule",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "severity": {
                "label": "severity",
                "type": "string",
                "required": True,
                "values": ["low", "medium", "high", "critical"],
            },
            "fired_at": {
                "label": "fired at",
                "type": "timestamp",
                "required": True,
            },
            "resolved_at": {
                "label": "resolved at",
                "type": "timestamp",
                "required": False,
            },
            "threshold": {
                "label": "threshold",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "observed": {
                "label": "observed",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "channel": {
                "label": "channel",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "dashboard": {
                "label": "dashboard",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "metrics": {
        "collection": "items",
        "fields": {
            "series_id": {
                "label": "series id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "metric": {
                "label": "metric",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "unit": {
                "label": "unit",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "window_start": {
                "label": "window start",
                "type": "timestamp",
                "required": True,
            },
            "window_end": {
                "label": "window end",
                "type": "timestamp",
                "required": True,
            },
            "minimum": {
                "label": "minimum",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "maximum": {
                "label": "maximum",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "average": {
                "label": "average",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "sample_count": {
                "label": "sample count",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
        },
    },
    "logs": {
        "collection": "items",
        "fields": {
            "entry_id": {
                "label": "entry id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "level": {
                "label": "level",
                "type": "string",
                "required": True,
                "values": ["debug", "info", "warning", "error", "fatal"],
            },
            "logged_at": {
                "label": "logged at",
                "type": "timestamp",
                "required": True,
            },
            "host": {
                "label": "host",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "message": {
                "label": "message",
                "type": "string",
                "required": True,
                "max_length": 2000,
            },
            "template": {
                "label": "template",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "exception": {
                "label": "exception",
                "type": "string",
                "required": False,
                "max_length": 2000,
            },
            "occurrences": {
                "label": "occurrences",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "source": {
                "label": "source",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "traces": {
        "collection": "items",
        "fields": {
            "trace_id": {
                "label": "trace id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "operation": {
                "label": "operation",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "started_at": {
                "label": "started at",
                "type": "timestamp",
                "required": True,
            },
            "duration_ms": {
                "label": "duration ms",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "status_code": {
                "label": "status code",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "span_count": {
                "label": "span count",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "root_service": {
                "label": "root service",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "error": {
                "label": "error",
                "type": "boolean",
                "required": True,
            },
            "link": {
                "label": "link",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "tickets": {
        "collection": "items",
        "fields": {
            "ticket_id": {
                "label": "ticket id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "title": {
                "label": "title",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "state": {
                "label": "state",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "priority": {
                "label": "priority",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "opened_at": {
                "label": "opened at",
                "type": "timestamp",
                "required": True,
            },
            "closed_at": {
                "label": "closed at",
                "type": "timestamp",
                "required": False,
            },
            "reporter": {
                "label": "reporter",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "link": {
                "label": "link",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "resolution": {
                "label": "resolution",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "changes": {
        "collection": "items",
        "fields": {
            "change_id": {
                "label": "change id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "summary": {
                "label": "summary",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "risk": {
                "label": "risk",
                "type": "string",
                "required": True,
                "values": ["low", "medium", "high"],
            },
            "approved_at": {
                "label": "approved at",
                "type": "timestamp",
                "required": True,
            },
            "applied_at": {
                "label": "applied at",
                "type": "timestamp",
                "required": False,
            },
            "approver": {
                "label": "approver",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "system": {
                "label": "system",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "rollback_plan": {
                "label": "rollback plan",
                "type": "string",
                "required": True,
                "max_length": 2000,
            },
            "window": {
                "label": "window",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "runbooks": {
        "collection": "items",
        "fields": {
            "runbook_id": {
                "label": "runbook id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "title": {
                "label": "title",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "service": {
                "label": "service",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "reviewed_at": {
                "label": "reviewed at",
                "type": "timestamp",
                "required": True,
            },
            "link": {
                "label": "link",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "author": {
                "label": "author",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "version": {
                "label": "version",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "steps": {
                "label": "steps",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "summary": {
                "label": "summary",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "dependencies": {
        "collection": "items",
        "fields": {
            "dependency_id": {
                "label": "dependency id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "name": {
                "label": "name",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "direction": {
                "label": "direction",
                "type": "string",
                "required": True,
                "values": ["upstream", "downstream"],
            },
            "protocol": {
                "label": "protocol",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "criticality": {
                "label": "criticality",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "owner_team": {
                "label": "owner team",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "timeout_ms": {
                "label": "timeout ms",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "healthy": {
                "label": "healthy",
                "type": "boolean",
                "required": True,
            },
            "endpoint": {
                "label": "endpoint",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "status": {
        "collection": "items",
        "fields": {
            "entry_id": {
                "label": "entry id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "component": {
                "label": "component",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "state": {
                "label": "state",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "posted_at": {
                "label": "posted at",
                "type": "timestamp",
                "required": True,
            },
            "updated_at": {
                "label": "updated at",
                "type": "timestamp",
                "required": True,
            },
            "audience": {
                "label": "audience",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "message": {
                "label": "message",
                "type": "string",
                "required": True,
                "max_length": 2000,
            },
            "published": {
                "label": "published",
                "type": "boolean",
                "required": True,
            },
            "region": {
                "label": "region",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
    "oncall": {
        "collection": "items",
        "fields": {
            "shift_id": {
                "label": "shift id",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "person": {
                "label": "person",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "rotation": {
                "label": "rotation",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
            "starts_at": {
                "label": "starts at",
                "type": "timestamp",
                "required": True,
            },
            "ends_at": {
                "label": "ends at",
                "type": "timestamp",
                "required": True,
            },
            "escalation_level": {
                "label": "escalation level",
                "type": "number",
                "required": True,
                "minimum": 0,
            },
            "phone": {
                "label": "phone",
                "type": "string",
                "required": False,
                "max_length": 200,
            },
            "acknowledged": {
                "label": "acknowledged",
                "type": "boolean",
                "required": False,
            },
            "timezone": {
                "label": "timezone",
                "type": "string",
                "required": True,
                "max_length": 200,
            },
        },
    },
}


def load_payload(directory, endpoint):
    """Read one response file, retrying while it cannot be read."""
    if endpoint in _CACHE:
        return _CACHE[endpoint]
    path = os.path.join(directory, endpoint + ".json")
    delay = BACKOFF_SECONDS
    for attempt in range(1, MAX_ATTEMPTS + 1):
        _ATTEMPTS[endpoint] = attempt
        try:
            with open(path, encoding="utf-8") as handle:
                payload = json.load(handle)
            _CACHE[endpoint] = payload
            return payload
        except (OSError, ValueError) as error:
            if attempt == MAX_ATTEMPTS:
                _ERRORS.append("could not read a response: " + type(error).__name__)
                return None
            time.sleep(delay)
            delay = delay * 2
    return None


def parse_timestamp(value):
    """Return an aware UTC datetime, or None when the value is not a timestamp."""
    if not isinstance(value, str):
        return None
    text = value.strip()
    if text.endswith("Z"):
        text = text[:-1] + "+00:00"
    try:
        parsed = datetime.datetime.fromisoformat(text)
    except ValueError:
        return None
    if parsed.tzinfo is None:
        parsed = parsed.replace(tzinfo=datetime.timezone.utc)
    return parsed.astimezone(datetime.timezone.utc)


def check_string(name, value, rule):
    if not isinstance(value, str):
        _ERRORS.append(name + " must be a string")
        return
    if len(value) > rule.get("max_length", 200):
        _ERRORS.append(name + " is too long")
    if "values" in rule and value not in rule["values"]:
        _ERRORS.append(name + " has an unknown value")


def check_number(name, value, rule):
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        _ERRORS.append(name + " must be a number")
        return
    if value < rule.get("minimum", 0):
        _ERRORS.append(name + " is below the minimum")


def check_boolean(name, value, rule):
    if not isinstance(value, bool):
        _ERRORS.append(name + " must be true or false")


def check_timestamp(name, value, rule):
    if parse_timestamp(value) is None:
        _ERRORS.append(name + " must be an ISO 8601 timestamp")


CHECKS = {
    "string": check_string,
    "number": check_number,
    "boolean": check_boolean,
    "timestamp": check_timestamp,
}


def check_item(item, fields):
    """Check one item of a response against its schema."""
    if not isinstance(item, dict):
        _ERRORS.append("item must be an object")
        return
    for name, rule in fields.items():
        value = item.get(name)
        if value is None:
            if rule["required"]:
                _ERRORS.append(name + " is required")
            continue
        CHECKS[rule["type"]](name, value, rule)
    for name in item:
        if name not in fields:
            _ERRORS.append(name + " is not expected")


def check_endpoint(directory, endpoint, schema):
    """Check every item of one response."""
    payload = load_payload(directory, endpoint)
    if payload is None:
        return
    if not isinstance(payload, dict):
        _ERRORS.append("response must be an object")
        return
    items = payload.get(schema["collection"])
    if not isinstance(items, list):
        _ERRORS.append("response has no items")
        return
    for item in items:
        check_item(item, schema["fields"])


def items_of(endpoint):
    """Return the cached items of an endpoint."""
    payload = _CACHE.get(endpoint)
    if not isinstance(payload, dict):
        return []
    items = payload.get("items")
    if not isinstance(items, list):
        return []
    return [item for item in items if isinstance(item, dict)]


def check_order(endpoint, first, second):
    """Check that one timestamp does not come after another."""
    for item in items_of(endpoint):
        start = parse_timestamp(item.get(first))
        end = parse_timestamp(item.get(second))
        if start and end and start > end:
            _ERRORS.append(first + " is after " + second)


def check_unique(endpoint, key):
    """Check that an identifier occurs once."""
    seen = set()
    for item in items_of(endpoint):
        value = item.get(key)
        if isinstance(value, str):
            if value in seen:
                _ERRORS.append(key + " is repeated")
            seen.add(value)


def check_consistency():
    """Check rules that span fields or items."""
    check_order("deployments", "started_at", "finished_at")
    check_order("alerts", "fired_at", "resolved_at")
    check_order("metrics", "window_start", "window_end")
    check_order("tickets", "opened_at", "closed_at")
    check_order("changes", "approved_at", "applied_at")
    check_order("oncall", "starts_at", "ends_at")
    for endpoint, schema in SCHEMAS.items():
        check_unique(endpoint, next(iter(schema["fields"])))
    for item in items_of("metrics"):
        low = item.get("minimum")
        high = item.get("maximum")
        if isinstance(low, (int, float)) and isinstance(high, (int, float)):
            if low > high:
                _ERRORS.append("minimum is above maximum")


def validate_directory(directory):
    """Validate every response of one incident."""
    for endpoint, schema in SCHEMAS.items():
        check_endpoint(directory, endpoint, schema)
    check_consistency()
    return list(_ERRORS)


def main(arguments):
    if not arguments:
        print("usage: validate_incident.py <working-directory> [...]")
        return 2
    failed = False
    for directory in arguments:
        errors = validate_directory(directory)
        print(os.path.basename(directory) + ": " + str(len(errors)) + " problem(s)")
        for error in errors:
            print("  " + error)
        failed = failed or bool(errors)
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
