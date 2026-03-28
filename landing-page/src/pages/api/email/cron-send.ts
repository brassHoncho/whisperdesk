import type { APIRoute } from 'astro';
import { db, dbAvailable, ensureEmailSequenceTable } from '../../../lib/db';
import { sendSequenceEmail } from '../../../lib/email';

// SEND_SCHEDULE[i] = minimum days_enrolled required before sending email (i+1)
// index = emails_sent value (number already sent, 0-indexed)
// SEND_SCHEDULE[0]=0 means: when emails_sent=0, send email 1 immediately on day 0
const SEND_SCHEDULE = [0, 3, 7, 10, 14, 17, 21, 24] as const;

// For local testing: add CRON_SECRET=any-value to landing-page/.env
// Without it, all POST requests return 401 (correct security behavior)
const CRON_SECRET =
  process.env.CRON_SECRET || (import.meta as any).env?.CRON_SECRET || '';

export const POST: APIRoute = async ({ request }) => {
  // Auth check
  const secret = request.headers.get('x-cron-secret') || '';
  if (!CRON_SECRET || secret !== CRON_SECRET) {
    return new Response('Unauthorized', { status: 401 });
  }

  if (!dbAvailable()) {
    return new Response(JSON.stringify({ sent: 0, skipped: 0, errors: 0, reason: 'db unavailable' }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });
  }

  let sent = 0;
  let skipped = 0;
  let errors = 0;

  try {
    await ensureEmailSequenceTable();

    const result = await db.execute({
      sql: `SELECT id, email, enrolled_at, emails_sent, unsubscribe_token
            FROM email_sequence
            WHERE unsubscribed = 0 AND emails_sent < 8
            LIMIT 500`,
      args: [],
    });

    for (const row of result.rows) {
      const rowData = row as {
        id: number;
        email: string;
        enrolled_at: string;
        emails_sent: number;
        unsubscribe_token: string;
      };

      try {
        const emailsSent = Number(rowData.emails_sent) || 0;
        const scheduledDay = SEND_SCHEDULE[emailsSent];

        // Compute days enrolled:
        // Date.now() → ms; new Date(enrolled_at).getTime() → parses SQLite
        // "YYYY-MM-DD HH:MM:SS" string to ms; divide by 86,400,000 ms/day
        const daysEnrolled = Math.floor(
          (Date.now() - new Date(rowData.enrolled_at).getTime()) / 86_400_000
        );

        if (daysEnrolled < scheduledDay) {
          skipped++;
          continue;
        }

        // Send the next email in sequence (emailsSent + 1 because it's 1-indexed)
        await sendSequenceEmail(rowData.email, emailsSent + 1, rowData.unsubscribe_token);

        // Only increment on success (sendSequenceEmail throws on Resend failure)
        await db.execute({
          sql: `UPDATE email_sequence SET emails_sent = emails_sent + 1 WHERE id = ?`,
          args: [rowData.id],
        });

        sent++;
      } catch (err) {
        console.error(`[cron-send] failed for ${(row as any).email}:`, err);
        errors++;
      }
    }
  } catch (err) {
    console.error('[cron-send] query error:', err);
    return new Response(JSON.stringify({ sent, skipped, errors, error: String(err) }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    });
  }

  console.log(`[cron-send] done: sent=${sent} skipped=${skipped} errors=${errors}`);
  return new Response(JSON.stringify({ sent, skipped, errors }), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
};
