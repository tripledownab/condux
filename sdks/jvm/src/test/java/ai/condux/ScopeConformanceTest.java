package ai.condux;

import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.Path;
import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.TreeMap;

/**
 * Drives sdks/conformance/scope-layers.tsv: how a request scope layers over the process scope, in every
 * SDK that has one.
 *
 * <p>It reads {@code ConduxScope.fields()}, the map the client serializes into each event, rather than the
 * sent JSON, because this SDK ships a JSON writer and no parser.
 */
public final class ScopeConformanceTest {
    private static final String NONE = "<none>";

    public static void main(String[] args) throws IOException {
        List<String[]> rows = readCases();
        // A fixture that failed to load reads exactly like one every case passed, so a floor is asserted.
        if (rows.size() < 15) {
            throw new AssertionError("scope-layers.tsv looks truncated: " + rows.size() + " case(s)");
        }
        for (String[] row : rows) {
            ConduxScope.clear();
            apply(row[1]);
            String[] inside;
            try (ConduxScope.RequestScope scope = ConduxScope.beginRequest()) {
                apply(row[2]);
                inside = describe(ConduxScope.fields());
            }
            String[] after = describe(ConduxScope.fields());
            check(row[3], inside[0], row[0] + ": user inside the request");
            check(row[4], inside[1], row[0] + ": tags inside the request");
            check(row[5], inside[2], row[0] + ": contexts inside the request");
            check(row[6], after[0], row[0] + ": user after");
            check(row[7], after[1], row[0] + ": tags after");
            check(row[8], after[2], row[0] + ": contexts after");
        }
        ConduxScope.clear();
        System.out.println("ScopeConformanceTest OK (" + rows.size() + " cases)");
    }

    private static void check(String expected, String actual, String what) {
        if (!expected.equals(actual)) {
            throw new AssertionError(what + ": expected " + expected + " but was " + actual);
        }
    }

    private static void apply(String steps) {
        if (steps.equals(NONE)) {
            return;
        }
        for (String step : steps.split(",")) {
            if (step.equals("clear")) {
                ConduxScope.clear();
                continue;
            }
            String target = step.substring(0, step.indexOf('='));
            String value = step.substring(step.indexOf('=') + 1);
            boolean cleared = value.isEmpty();
            if (target.equals("user")) {
                ConduxScope.setUser(cleared ? null : Map.of("id", value));
            } else if (target.startsWith("tag:")) {
                ConduxScope.setTag(target.substring(4), cleared ? null : value);
            } else if (target.startsWith("ctx:")) {
                ConduxScope.setContext(target.substring(4), cleared ? null : new LinkedHashMap<>(Map.of("value", value)));
            } else {
                throw new IllegalArgumentException("unknown step " + step);
            }
        }
    }

    @SuppressWarnings("unchecked")
    private static String[] describe(Map<String, Object> fields) {
        Map<String, String> user = (Map<String, String>) fields.get("user");
        Map<String, String> tags = (Map<String, String>) fields.get("tags");
        Map<String, Object> contexts = (Map<String, Object>) fields.get("contexts");
        List<String> tagPairs = new ArrayList<>();
        if (tags != null) {
            new TreeMap<>(tags).forEach((key, value) -> tagPairs.add(key + "=" + value));
        }
        return new String[] {
            // A user key holding null is a defect of its own (a clear leaking onto the wire), so it
            // reads as "null" and matches no expectation, rather than as <none>.
            !fields.containsKey("user") ? NONE : user == null ? "null" : user.get("id"),
            tags == null ? NONE : String.join(",", tagPairs),
            contexts == null ? NONE : String.join(",", new TreeMap<>(contexts).keySet()),
        };
    }

    // The fixture is shared across the fleet, so it sits above this SDK; walk up for it.
    private static List<String[]> readCases() throws IOException {
        Path fixture = null;
        for (Path dir = Path.of("").toAbsolutePath(); dir != null; dir = dir.getParent()) {
            Path candidate = dir.resolve("sdks/conformance/scope-layers.tsv");
            if (Files.exists(candidate)) {
                fixture = candidate;
                break;
            }
        }
        if (fixture == null) {
            throw new IOException("sdks/conformance/scope-layers.tsv not found above " + Path.of("").toAbsolutePath());
        }
        List<String[]> rows = new ArrayList<>();
        for (String line : Files.readAllLines(fixture, StandardCharsets.UTF_8)) {
            if (!line.isBlank() && !line.startsWith("#")) {
                rows.add(line.split("\t", -1));
            }
        }
        return rows;
    }
}
