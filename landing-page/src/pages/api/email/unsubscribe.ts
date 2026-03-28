import type { APIRoute } from 'astro';
import { db, dbAvailable, ensureEmailSequenceTable } from '../../../lib/db';

export const GET: APIRoute = async ({ url }) => {
  const token = url.searchParams.get('token') || '';

  if (dbAvailable() && token) {
    try {
      await ensureEmailSequenceTable();
      await db.execute({
        sql: `UPDATE email_sequence SET unsubscribed = 1 WHERE unsubscribe_token = ?`,
        args: [token],
      });
    } catch (err) {
      console.error('[unsubscribe] error:', err);
    }
  }

  // Always return a confirmation page — even if token not found
  const html = `<!DOCTYPE html>
<html lang="en">
<head>
  <meta charset="UTF-8">
  <meta name="viewport" content="width=device-width, initial-scale=1.0">
  <title>Unsubscribed — Whisper Desk</title>
  <style>
    body { background:#030712; color:#e2e8f0; font-family:system-ui,Arial,sans-serif;
           display:flex; align-items:center; justify-content:center; min-height:100vh; margin:0; }
    .box { max-width:420px; text-align:center; padding:40px 24px; }
    h1 { color:#ffffff; font-size:24px; font-weight:700; margin:0 0 12px; }
    p { color:#94a3b8; font-size:15px; line-height:1.6; margin:0 0 24px; }
    a { color:#e8a04d; text-decoration:none; font-weight:500; }
    a:hover { text-decoration:underline; }
  </style>
</head>
<body>
  <div class="box">
    <h1>You've been unsubscribed</h1>
    <p>You won't receive any more Whisper Desk tips emails.</p>
    <a href="https://whisperdesk.net">← Back to Whisper Desk</a>
  </div>
</body>
</html>`;

  return new Response(html, {
    status: 200,
    headers: { 'Content-Type': 'text/html; charset=utf-8' },
  });
};
