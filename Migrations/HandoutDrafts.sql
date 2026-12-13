-- Embedded in 20261212185000_HandoutDrafts. Do not apply twice.
CREATE TABLE IF NOT EXISTS public."HandoutDrafts" (
    "StaffId" uuid NOT NULL REFERENCES public."Staff" ("Id") ON DELETE CASCADE,
    "Key" text NOT NULL CHECK (char_length("Key") BETWEEN 1 AND 200),
    "Rev" bigint NOT NULL CHECK ("Rev" > 0),
    "Payload" jsonb NULL CHECK ("Payload" IS NULL OR jsonb_typeof("Payload") = 'object'),
    PRIMARY KEY ("StaffId", "Key")
);
