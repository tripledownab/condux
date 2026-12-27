"use client";

import { type AbstractIntlMessages, NextIntlClientProvider } from "next-intl";
import { type ReactNode, useSyncExternalStore } from "react";
import { DEFAULT_TIME_ZONE } from "@/src/lib/time";

// The next-intl provider for every client component, in the viewer's own time zone. The server cannot
// know that zone, so its markup and the first client render use DEFAULT_TIME_ZONE. React switches to the
// browser's zone straight after hydration: useSyncExternalStore renders the server snapshot while
// hydrating, so a date rendered on the server never mismatches. The pages stay prebuilt, since nothing
// here reads the request.

// The browser's zone does not change while a page is open in any way worth listening for.
const subscribe = () => () => {};
const readBrowserZone = () => Intl.DateTimeFormat().resolvedOptions().timeZone || DEFAULT_TIME_ZONE;
const readServerZone = () => DEFAULT_TIME_ZONE;

export function ViewerIntlProvider({
  locale,
  messages,
  children,
}: {
  locale: string;
  messages: AbstractIntlMessages;
  children: ReactNode;
}) {
  const timeZone = useSyncExternalStore(subscribe, readBrowserZone, readServerZone);
  return (
    <NextIntlClientProvider locale={locale} messages={messages} timeZone={timeZone}>
      {children}
    </NextIntlClientProvider>
  );
}
