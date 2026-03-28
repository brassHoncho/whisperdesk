import { createClient } from '@libsql/client';

const TURSO_URL = process.env.TURSO_URL || (import.meta as any).env?.TURSO_URL || '';
const TURSO_AUTH_TOKEN = process.env.TURSO_AUTH_TOKEN || (import.meta as any).env?.TURSO_AUTH_TOKEN || '';

export function dbAvailable(): boolean {
  return !!TURSO_URL;
}

const _client = TURSO_URL
  ? createClient({ url: TURSO_URL, authToken: TURSO_AUTH_TOKEN })
  : null;

// db is only safe to use after checking dbAvailable()
export const db = _client!;

// ─── Table Helpers ──────────────────────────────────────────────────────────
// Each helper is idempotent — safe to call on every request.

export async function ensureEventsTable(): Promise<void> {
  if (!_client) return;
  await _client.execute(`
    CREATE TABLE IF NOT EXISTS events (
      id           INTEGER PRIMARY KEY AUTOINCREMENT,
      user_id      TEXT,
      event_type   TEXT NOT NULL,
      properties   TEXT,
      variant      TEXT,
      referrer     TEXT,
      user_agent   TEXT,
      ip_hash      TEXT,
      page_path    TEXT,
      utm_source   TEXT,
      utm_medium   TEXT,
      utm_campaign TEXT,
      utm_content  TEXT,
      utm_term     TEXT,
      click_id     TEXT,
      timestamp    DATETIME DEFAULT CURRENT_TIMESTAMP
    )
  `);
}

export async function ensurePurchasesTable(): Promise<void> {
  if (!_client) return;
  await _client.execute(`
    CREATE TABLE IF NOT EXISTS purchases (
      id              INTEGER PRIMARY KEY AUTOINCREMENT,
      email           TEXT NOT NULL,
      amount_cents    INTEGER,
      currency        TEXT DEFAULT 'USD',
      product_type    TEXT,
      order_id        TEXT UNIQUE,
      visitor_id      TEXT,
      source          TEXT,
      raw_payload     TEXT,
      revoked_at      DATETIME,
      created_at      DATETIME DEFAULT CURRENT_TIMESTAMP
    )
  `);
}

export async function ensureLicensesTable(): Promise<void> {
  if (!_client) return;
  await _client.execute(`
    CREATE TABLE IF NOT EXISTS licenses (
      id           INTEGER PRIMARY KEY AUTOINCREMENT,
      email        TEXT NOT NULL,
      license_key  TEXT NOT NULL,
      product_type TEXT,
      max_devices  INTEGER DEFAULT 1,
      order_id     TEXT,
      revoked_at   DATETIME,
      updated_at   DATETIME,
      created_at   DATETIME DEFAULT CURRENT_TIMESTAMP
    )
  `);
}

export async function ensureDeviceBindingsTable(): Promise<void> {
  if (!_client) return;
  await _client.execute(`
    CREATE TABLE IF NOT EXISTS device_bindings (
      id                 INTEGER PRIMARY KEY AUTOINCREMENT,
      email              TEXT NOT NULL,
      device_fingerprint TEXT NOT NULL,
      device_name        TEXT,
      license_key        TEXT NOT NULL,
      created_at         DATETIME DEFAULT CURRENT_TIMESTAMP,
      UNIQUE(email, device_fingerprint)
    )
  `);
}

export async function ensureCustomScriptsTable(): Promise<void> {
  if (!_client) return;
  await _client.execute(`
    CREATE TABLE IF NOT EXISTS custom_scripts (
      id             INTEGER PRIMARY KEY AUTOINCREMENT,
      name           TEXT NOT NULL,
      script_content TEXT NOT NULL,
      placement      TEXT DEFAULT 'body_end',
      enabled        BOOLEAN DEFAULT 1,
      created_at     DATETIME DEFAULT CURRENT_TIMESTAMP
    )
  `);
}

export async function ensureEmailSequenceTable(): Promise<void> {
  if (!_client) return;
  await _client.execute(`
    CREATE TABLE IF NOT EXISTS email_sequence (
      id                INTEGER PRIMARY KEY AUTOINCREMENT,
      email             TEXT UNIQUE NOT NULL,
      enrolled_at       DATETIME DEFAULT CURRENT_TIMESTAMP,
      emails_sent       INTEGER DEFAULT 0,
      source            TEXT DEFAULT 'web',
      unsubscribed      BOOLEAN DEFAULT 0,
      unsubscribe_token TEXT UNIQUE NOT NULL
    )
  `);
  await _client.execute(`
    CREATE INDEX IF NOT EXISTS idx_email_seq_email ON email_sequence(email)
  `);
  await _client.execute(`
    CREATE INDEX IF NOT EXISTS idx_email_seq_enrolled ON email_sequence(enrolled_at)
  `);
  await _client.execute(`
    CREATE INDEX IF NOT EXISTS idx_email_seq_unsub ON email_sequence(unsubscribed)
  `);
}
