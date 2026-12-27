"""Drives sdks/conformance/scope-layers.tsv: how a request scope layers over the process scope.

The cases live in that file so every SDK with a request scope asserts against one artifact. Events go
through the public capture path, so what is checked is what the relay would receive.
"""

from __future__ import annotations

import json
import unittest
from pathlib import Path

import condux

FIXTURE = Path(__file__).resolve().parents[2] / "conformance" / "scope-layers.tsv"
NONE = "<none>"


def read_cases():
    rows = [
        line.rstrip("\n").split("\t")
        for line in FIXTURE.read_text(encoding="utf-8").splitlines()
        if line.strip() and not line.startswith("#")
    ]
    return rows


def apply(steps: str) -> None:
    if steps == NONE:
        return
    for step in steps.split(","):
        if step == "clear":
            condux.clear_scope()
            continue
        target, value = step.split("=", 1)
        cleared = value == ""
        if target == "user":
            condux.set_user(None if cleared else {"id": value})
        elif target.startswith("tag:"):
            condux.set_tag(target[4:], None if cleared else value)
        elif target.startswith("ctx:"):
            condux.set_context(target[4:], None if cleared else {"value": value})
        else:
            raise ValueError(f"unknown step {step}")


def describe(event: dict) -> dict:
    tags = event.get("tags")
    contexts = event.get("contexts")
    return {
        "user": str(event["user"]["id"]) if "user" in event else NONE,
        "tags": ",".join(f"{key}={tags[key]}" for key in sorted(tags)) if tags else NONE,
        "contexts": ",".join(sorted(contexts)) if contexts else NONE,
    }


class ScopeConformanceTest(unittest.TestCase):
    def test_the_fixture_loaded(self):
        # A fixture that failed to load reads exactly like one every case passed, so a floor is asserted.
        self.assertGreaterEqual(len(read_cases()), 15, f"{FIXTURE} looks truncated")

    def test_every_case(self):
        for name, process, request, user, tags, contexts, after_user, after_tags, after_contexts in read_cases():
            with self.subTest(name):
                bodies: list = []
                condux.init(
                    "http://pub123@relay.test/7",
                    transport=lambda url, headers, body: (bodies.append(json.loads(body.decode())), (200, {}))[1],
                    sleep=lambda ms: None,
                )
                condux.clear_scope()
                apply(process)
                with condux.request_scope():
                    apply(request)
                    condux.capture_message("inside")
                condux.capture_message("after")

                inside, after = (describe(body) for body in bodies)
                self.assertEqual(inside, {"user": user, "tags": tags, "contexts": contexts}, "inside the request")
                self.assertEqual(after, {"user": after_user, "tags": after_tags, "contexts": after_contexts}, "after")
        condux.clear_scope()


if __name__ == "__main__":
    unittest.main()
