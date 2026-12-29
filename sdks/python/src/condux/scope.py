"""Ambient event enrichment: who the user is, which tags and contexts apply, and the breadcrumb trail
leading up to an error.

Set once (or as the app's state changes) and every subsequent event carries it — the first triage
questions ("which customer, which plan, what did they do last") answered without threading anything
through capture calls. The relay already scrubs all of these at ingest and derives the pseudonymous
users-affected key from the user fields.

There are two layers, and the distinction is the whole point:

* **Process state**, set at startup and shared by everything. Right for facts about the deployment.
* **A request scope**, active only inside ``with request_scope():``. Right for facts about one request.

Without the second layer, ``set_user`` in a web app is a cross-request leak: a server handles requests
concurrently, so one request's user would attach to another request's error. That is worse than having
no user at all, because it is confidently wrong and points an investigation at the wrong customer. The
integrations open a request scope for you, so a ``set_user`` inside a view stays inside that request.

A :class:`contextvars.ContextVar` carries it, which covers threads and asyncio with one mechanism: a
thread pool worker and an ``await`` chain each see their own value. The token is always reset on the way
out, because WSGI servers reuse threads and a value left behind would surface in the next request served
by that worker.
"""

from __future__ import annotations

import secrets
import time
from contextlib import contextmanager
from contextvars import ContextVar
from typing import Any, Dict, Iterator, Optional

# Newest trail wins: a long-lived process drops the oldest crumbs rather than growing without bound.
MAX_BREADCRUMBS = 30

_user: Optional[Dict[str, str]] = None
_tags: Dict[str, str] = {}
_contexts: Dict[str, Dict[str, Any]] = {}
_breadcrumbs: list = []

# None means no request is in flight, so writes fall through to the process state above. That fallback is
# what keeps a startup-time set_tag working exactly as it did before request scopes existed.
_request_state: ContextVar[Optional[Dict[str, Any]]] = ContextVar("condux_request_scope", default=None)


# A request scope with no "user" key inherits the process user. In its tags and contexts a None is an
# explicit clear, kept so that it hides the process value for that request: otherwise a user set outside
# any request (middleware registered in the wrong order) would ride every request that tried to clear it.
def _new_state() -> Dict[str, Any]:
    return {"tags": {}, "contexts": {}, "breadcrumbs": [], "scope_id": secrets.token_hex(8), "ended_at": None}


# The context an event from an ended request scope carries. Work the request started keeps the scope after
# the request, so its events keep the request's user, which is right for the request's own follow up work
# and wrong for a shared loop that happened to start there. The SDK cannot tell them apart; the server can,
# from how long after the end they arrive.
SCOPE_CONTEXT = "condux_scope"


@contextmanager
def request_scope() -> Iterator[None]:
    """Isolate enrichment to one request. Anything set inside is visible only to events captured inside.

    The integrations wrap each request in this. Call it directly for a background job or consumer, which
    has the same problem: many in flight at once, each wanting its own identity on its own events.

    Work the request starts that outlives it (an asyncio task, a ``call_later`` callback, ``to_thread``)
    carries the scope with its copy of the context and keeps its values. On the way out the scope records
    when the request ended, so that work's events carry a ``condux_scope`` context saying how long ago.
    """
    state = _new_state()
    token = _request_state.set(state)
    try:
        yield
    finally:
        state["ended_at"] = time.monotonic()
        # Always reset. A thread returned to a WSGI pool with state still attached would hand it to the
        # next request that worker picks up, which is the exact leak this exists to prevent.
        _request_state.reset(token)


def set_user(user: Optional[Dict[str, str]]) -> None:
    """Attach the signed-in user (``id``/``email``/``username``) to subsequent events; None clears.

    Inside a request scope this applies to that request alone; outside one it is process wide.
    """
    global _user
    state = _request_state.get()
    if state is not None:
        state["user"] = dict(user) if user is not None else None
        return
    _user = dict(user) if user is not None else None


def set_tag(key: str, value: Optional[str]) -> None:
    """Attach a tag to subsequent events; None removes it."""
    state = _request_state.get()
    if state is not None:
        state["tags"][key] = value
    elif value is None:
        _tags.pop(key, None)
    else:
        _tags[key] = value


def set_context(name: str, context: Optional[Dict[str, Any]]) -> None:
    """Attach a named context object to subsequent events; None removes it."""
    state = _request_state.get()
    copied = dict(context) if context is not None else None
    if state is not None:
        state["contexts"][name] = copied
    elif copied is None:
        _contexts.pop(name, None)
    else:
        _contexts[name] = copied


def add_breadcrumb(
    message: str,
    *,
    category: Optional[str] = None,
    level: Optional[str] = None,
    type: Optional[str] = None,  # noqa: A002 - the Sentry wire field is named "type"
    data: Optional[Dict[str, Any]] = None,
    timestamp: Optional[float] = None,
) -> None:
    """Record a breadcrumb; the trail (newest last, capped) rides every subsequent event."""
    crumb: Dict[str, Any] = {"message": message, "timestamp": time.time() if timestamp is None else timestamp}
    if category is not None:
        crumb["category"] = category
    if level is not None:
        crumb["level"] = level
    if type is not None:
        crumb["type"] = type
    if data is not None:
        crumb["data"] = data

    state = _request_state.get()
    trail = _breadcrumbs if state is None else state["breadcrumbs"]
    trail.append(crumb)
    if len(trail) > MAX_BREADCRUMBS:
        del trail[: len(trail) - MAX_BREADCRUMBS]


def clear_scope() -> None:
    """Reset all ambient state. Inside a request scope it resets only that scope, which then inherits the
    process values again; to sign a user out of a request, call ``set_user(None)`` instead.
    """
    global _user
    state = _request_state.get()
    if state is not None:
        # The values go, each replaced in place so a capture on another thread never finds a key missing;
        # which scope this is and when its request ended stay.
        state.pop("user", None)
        state["tags"] = {}
        state["contexts"] = {}
        state["breadcrumbs"] = []
        return
    _user = None
    _tags.clear()
    _contexts.clear()
    _breadcrumbs.clear()


def scope_fields() -> Dict[str, Any]:
    """The scope's contribution to an event, holding only the keys that are actually set so an
    unenriched event keeps its exact wire shape. Breadcrumbs use the Sentry ``{"values": []}`` envelope.

    The request scope layers over the process state rather than replacing it, so a request keeps the
    deployment-wide tags while overriding the ones it sets itself. A request's clear hides the process value.
    """
    state = _request_state.get() or {}

    user = state["user"] if "user" in state else _user
    tags = {key: value for key, value in {**_tags, **state.get("tags", {})}.items() if value is not None}
    contexts = {
        name: value for name, value in {**_contexts, **state.get("contexts", {})}.items() if value is not None
    }
    ended_at = state.get("ended_at")
    if ended_at is not None:
        ended_ms_ago = int((time.monotonic() - ended_at) * 1000)
        contexts[SCOPE_CONTEXT] = {"ended_ms_ago": ended_ms_ago, "scope_id": state.get("scope_id")}
    # Concatenated, not merged: the trail is a sequence, and the process-level crumbs genuinely happened
    # before the ones recorded during the request.
    breadcrumbs = [*_breadcrumbs, *state.get("breadcrumbs", [])][-MAX_BREADCRUMBS:]

    fields: Dict[str, Any] = {}
    if user is not None:
        fields["user"] = dict(user)
    if tags:
        fields["tags"] = dict(tags)
    if contexts:
        fields["contexts"] = {name: dict(values) for name, values in contexts.items()}
    if breadcrumbs:
        fields["breadcrumbs"] = {"values": list(breadcrumbs)}
    return fields
