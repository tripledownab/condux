import { getRequestConfig } from "next-intl/server";
import { DEFAULT_TIME_ZONE } from "@/src/lib/time";

// next-intl request config. The dashboard ships a single locale for now (English); the messages live
// in one catalog per locale (messages/<locale>.json). Adding a language later means adding a catalog
// and, if we want URL-based switching, the [locale] routing - the call sites already use keys.
//
// The time zone here is what the server renders in. Client components render in the viewer's own zone
// through ViewerIntlProvider, which starts from this same value so hydration matches.
const LOCALE = "en";

export default getRequestConfig(async () => ({
  locale: LOCALE,
  messages: (await import(`../messages/${LOCALE}.json`)).default,
  timeZone: DEFAULT_TIME_ZONE,
}));
