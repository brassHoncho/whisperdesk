import type { APIRoute } from 'astro';
import { db, dbAvailable, ensureEmailSequenceTable } from '../../../lib/db';

function isValidEmail(email: string): boolean {
  return /^[^\s@]+@[^\s@]+\.[^\s@]+$/.test(email);
}

export const POST: APIRoute = async ({ request }) => {
  // Always return 200 — never surface errors to user
  try {
    const body = await request.json() as { email?: string; source?: string };
    const email = (body.email || '').toLowerCase().trim();
    const source = body.source === 'app' ? 'app' : 'web';

    if (!email || !isValidEmail(email)) {
      // Web: return 400 on invalid email. App: silently return 200 (spec requirement)
      const status = source === 'app' ? 200 : 400;
      return new Response(JSON.stringify({ ok: false, error: 'Invalid email' }), {
        status,
        headers: { 'Content-Type': 'application/json' },
      });
    }

    if (!dbAvailable()) {
      return new Response(JSON.stringify({ ok: true }), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }

    await ensureEmailSequenceTable();

    // Upsert behaviour:
    //   - Fresh user: INSERT
    //   - Partial/completed/unsubscribed: INSERT OR IGNORE (do nothing — preserve existing state)
    //   Re-enrollment after completion or after unsubscribing requires manual DB action
    const token = crypto.randomUUID();

    await db.execute({
      sql: `INSERT OR IGNORE INTO email_sequence (email, source, unsubscribe_token)
            VALUES (?, ?, ?)`,
      args: [email, source, token],
    });

    // Also upsert into signups table for consistency
    try {
      await db.execute({
        sql: `CREATE TABLE IF NOT EXISTS signups (
          id         INTEGER PRIMARY KEY AUTOINCREMENT,
          email      TEXT UNIQUE,
          source     TEXT,
          created_at DATETIME DEFAULT CURRENT_TIMESTAMP
        )`,
        args: [],
      });
      await db.execute({
        sql: `INSERT OR IGNORE INTO signups (email, source) VALUES (?, ?)`,
        args: [email, source],
      });
    } catch {
      // signups table is best-effort
    }

    return new Response(JSON.stringify({ ok: true }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });
  } catch (err) {
    console.error('[subscribe] error:', err);
    return new Response(JSON.stringify({ ok: true }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });
  }
};
