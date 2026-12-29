"""Work that outlives the request it was started in.

asyncio copies the context into every task, ``call_later`` callback and ``to_thread`` call, request scope
included, so that work keeps the request's values after the request ends. Its events then say how long ago
the request ended, so the server can tell the request's own follow up work from a shared loop that happened
to start inside it.
"""

from __future__ import annotations

import asyncio
import json
import re
import threading
import unittest
from pathlib import Path

import condux
from condux import scope


def _seen():
    fields = scope.scope_fields()
    return (fields.get("user") or {}).get("id"), (fields.get("contexts") or {}).get(scope.SCOPE_CONTEXT)


class RequestScopeLifetimeTest(unittest.TestCase):
    def setUp(self) -> None:
        condux.clear_scope()

    def tearDown(self) -> None:
        condux.clear_scope()

    def test_work_started_in_a_request_keeps_its_user_and_says_the_request_ended(self):
        seen = {}

        async def main() -> None:
            loop = asyncio.get_running_loop()
            ended = asyncio.Event()
            ended_in_thread = threading.Event()
            called_later = asyncio.Event()

            async def task() -> None:
                await ended.wait()
                seen["create_task"] = _seen()

            def later() -> None:
                seen["call_later"] = _seen()
                called_later.set()

            def in_thread() -> None:
                ended_in_thread.wait()
                seen["to_thread"] = _seen()

            with condux.request_scope():
                condux.set_user({"id": "alice"})
                seen["during"] = _seen()
                running = asyncio.create_task(task())
                loop.call_later(0.04, later)
                threaded = asyncio.create_task(asyncio.to_thread(in_thread))
            await asyncio.sleep(0.03)
            ended.set()
            ended_in_thread.set()
            await asyncio.gather(running, threaded, called_later.wait())

        asyncio.run(main())

        self.assertEqual(("alice", None), seen.pop("during"))
        ids = set()
        for where, (user, context) in seen.items():
            self.assertEqual("alice", user, where)
            self.assertGreaterEqual(context["ended_ms_ago"], 20, where)
            self.assertRegex(context["scope_id"], re.compile("^[0-9a-f]{16}$"), where)
            ids.add(context["scope_id"])
        self.assertEqual(1, len(ids))

    def test_outside_any_request_an_event_carries_no_scope_context(self):
        condux.set_tag("service", "billing")

        self.assertNotIn("contexts", scope.scope_fields())

    def test_clearing_an_ended_scope_keeps_its_id_and_its_end(self):
        async def main():
            ended = asyncio.Event()

            async def worker():
                await ended.wait()
                before = _seen()[1]
                condux.clear_scope()
                return before, _seen()

            with condux.request_scope():
                condux.set_user({"id": "alice"})
                task = asyncio.create_task(worker())
            ended.set()
            return await task

        before, (user, after) = asyncio.run(main())

        self.assertIsNone(user)
        self.assertEqual(before["scope_id"], after["scope_id"])
        self.assertGreaterEqual(after["ended_ms_ago"], before["ended_ms_ago"])

    def test_clearing_never_leaves_the_scope_without_its_id_or_end(self):
        # A capture on another thread reads the scope while clear_scope runs, so no moment may lack a key it
        # reads. The state here fails the moment either key is removed, even briefly.
        class Watched(dict):
            def clear(self):
                raise AssertionError("clear_scope emptied the whole state")

            def pop(self, key, *default):
                if key in ("scope_id", "ended_at"):
                    raise AssertionError(f"clear_scope removed {key}")
                return super().pop(key, *default)

            def __delitem__(self, key):
                if key in ("scope_id", "ended_at"):
                    raise AssertionError(f"clear_scope removed {key}")
                super().__delitem__(key)

        state = Watched(scope._new_state(), user={"id": "alice"}, ended_at=1.0)
        token = scope._request_state.set(state)
        try:
            condux.clear_scope()
        finally:
            scope._request_state.reset(token)

        self.assertNotIn("user", state)
        self.assertEqual(1.0, state["ended_at"])

    def test_each_request_scope_has_its_own_id(self):
        async def main():
            ended = asyncio.Event()

            async def read():
                await ended.wait()
                return _seen()[1]["scope_id"]

            tasks = []
            for _ in range(2):
                with condux.request_scope():
                    tasks.append(asyncio.create_task(read()))
            ended.set()
            return await asyncio.gather(*tasks)

        first, second = asyncio.run(main())

        self.assertNotEqual(first, second)


FIXTURE = Path(__file__).resolve().parents[2] / "conformance" / "scope-context.tsv"


class ScopeContextFixtureTest(unittest.TestCase):
    """The context's name and keys are the fleet's, in sdks/conformance/scope-context.tsv."""

    def test_the_scope_context_matches_the_fleet_fixture(self):
        rows = [line.split("\t") for line in FIXTURE.read_text().splitlines() if line and not line.startswith("#")]
        self.assertGreaterEqual(len(rows), 3, "scope-context.tsv looks truncated")
        name = next(row[1] for row in rows if row[0] == "context")
        keys = sorted(row[1] for row in rows if row[0] == "key")

        bodies = []
        condux.init("http://pub123@relay.test/7", transport=lambda url, headers, body: (bodies.append(body), (200, {}))[1])

        async def main():
            ended = asyncio.Event()

            async def capture():
                await ended.wait()
                condux.capture_message("after")

            with condux.request_scope():
                task = asyncio.create_task(capture())
            ended.set()
            await task

        asyncio.run(main())
        context = json.loads(bodies[-1].decode())["contexts"][name]

        self.assertEqual(scope.SCOPE_CONTEXT, name)
        self.assertEqual(keys, sorted(context))
        self.assertIsInstance(context["ended_ms_ago"], int)
        self.assertGreaterEqual(context["ended_ms_ago"], 0)
        self.assertRegex(context["scope_id"], "^[0-9a-f]{16}$")


if __name__ == "__main__":
    unittest.main()
