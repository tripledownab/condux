-- R8 / ProGuard mappings (ADR-0057): the mapping.txt CI uploads per Android build, so obfuscated
-- Java frames can be read, and grouped, as the original classes and methods. Idempotent: replayed whole
-- whenever the migration files change other than by new ones sorting last (ADR-0054).

-- One mapping per project, release and dist: an Android build reports its release as versionName+versionCode
-- and its dist as the versionCode, and a re-upload of the same build replaces the row. The uuid is the
-- Sentry Gradle plugin's ProGuard UUID, set only when CI names one, for events that carry a proguard debug
-- image. byte_size is what the org's upload quota counts: the stored object and the index rows below.
CREATE TABLE IF NOT EXISTS proguard_mappings (
    id          UUID        PRIMARY KEY,
    project_id  BIGINT      NOT NULL REFERENCES projects (id) ON DELETE CASCADE,
    release     TEXT        NOT NULL,
    dist        TEXT        NOT NULL DEFAULT '',
    uuid        UUID,
    object_key  TEXT        NOT NULL,
    byte_size   BIGINT      NOT NULL,
    created_at  TIMESTAMPTZ NOT NULL DEFAULT now(),
    UNIQUE (project_id, release, dist)
);

CREATE INDEX IF NOT EXISTS proguard_mappings_by_uuid ON proguard_mappings (project_id, uuid) WHERE uuid IS NOT NULL;

-- One row per obfuscated class: its original name and the lines retracing reads (Condux.Core.Proguard),
-- looked up by the obfuscated names a crash carries, and by original name for an inlined class's source file.
-- body_chars is the body's length, which a crash's read budget sums without reading the body.
CREATE TABLE IF NOT EXISTS proguard_classes (
    mapping_id  UUID NOT NULL REFERENCES proguard_mappings (id) ON DELETE CASCADE,
    obfuscated  TEXT NOT NULL,
    original    TEXT NOT NULL,
    body        TEXT NOT NULL,
    body_chars  INT  NOT NULL,
    PRIMARY KEY (mapping_id, obfuscated)
);

CREATE INDEX IF NOT EXISTS proguard_classes_by_original ON proguard_classes (mapping_id, original);

-- Every uploaded artifact, whatever its kind: what the quota ranks, and what decides whether a row still
-- names a stored object (the orphan sweep and the deletion queue). One list for those reads; a fourth kind
-- also needs its own delete in eviction and expiry, and a root in the trigger below. A debug file counts its
-- obfuscation map's cost too. Replaced rather than created, so a replay leaves the current definition.
CREATE OR REPLACE VIEW uploaded_objects AS
    SELECT 's'::text AS kind, id, project_id, object_key, byte_size, created_at FROM sourcemap_artifacts
    UNION ALL
    SELECT 'd', id, project_id, object_key, byte_size + dart_symbol_map_bytes, created_at FROM debug_files
    UNION ALL
    SELECT 'p', id, project_id, object_key, byte_size, created_at FROM proguard_mappings;

-- A deleted project's objects under every root, now including mappings. The roots are
-- Condux.Core.SourceMaps.ProjectObjectKeys.Roots, pinned by UploadStorageTest. Replacing a function is
-- atomic, so the trigger 0062 created keeps firing throughout.
CREATE OR REPLACE FUNCTION queue_deleted_project_objects() RETURNS trigger AS $$
BEGIN
    INSERT INTO object_deletions (object_key, is_prefix)
    VALUES ('sourcemaps/' || OLD.id || '/', TRUE), ('debug-files/' || OLD.id || '/', TRUE),
           ('proguard-mappings/' || OLD.id || '/', TRUE)
    ON CONFLICT (object_key) DO NOTHING;
    RETURN OLD;
END;
$$ LANGUAGE plpgsql;
