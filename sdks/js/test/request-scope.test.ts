import assert from "node:assert/strict";
import { test } from "node:test";
import {
  type FetchLike,
  captureException,
  clearScope,
  init,
  setTag,
  setUser,
  withRequestScope,
} from "../src/index.ts";

// Importing the Node package is all an application does, so this must isolate requests with no store
// installed by hand: the core alone keeps one copy, and with it six concurrent requests all reported
// the last writer's user.
test("importing @condux/node isolates each request scope across awaits", async () => {
  const sent: string[] = [];
  const fetch: FetchLike = async (_url, request) => {
    sent.push(request.body);
    return { status: 202, headers: { get: () => null } };
  };
  init({ dsn: "http://pub123@relay.test/7", fetch, sendModules: false });
  clearScope();

  const users = ["u-1", "u-2", "u-3", "u-4", "u-5", "u-6"];
  await Promise.all(
    users.map((id, index) =>
      withRequestScope(async () => {
        setUser({ id });
        setTag("request_user", id);
        await new Promise((resolve) => setTimeout(resolve, 30 - index * 5));
        await captureException(new Error(`failure for ${id}`), false);
      }),
    ),
  );

  const events = sent.map((body) => JSON.parse(body));
  assert.equal(events.length, users.length);
  for (const event of events) {
    const expected = event.exception.values[0].value.replace("failure for ", "");
    assert.equal(event.user.id, expected);
    assert.equal(event.tags.request_user, expected);
  }
});
