import { Resend } from 'resend';
import { renderEmail } from '../emails/render';
import { SUBJECTS } from '../emails/subjects';

const RESEND_API_KEY =
  process.env.RESEND_API_KEY ||
  (import.meta as any).env?.RESEND_API_KEY ||
  '';

const FROM_ADDRESS = 'Whisper Desk <tips@whisperdesk.net>';

function getResend(): Resend | null {
  if (!RESEND_API_KEY) {
    console.error('[email] RESEND_API_KEY not set — email not sent');
    return null;
  }
  return new Resend(RESEND_API_KEY);
}

/**
 * Send a license delivery email on purchase.
 * Called by src/pages/api/webhooks/stripe.ts with this exact 5-argument signature:
 *   sendLicenseEmail(email, customerName, licenseKey, productName, maxDevices)
 */
export async function sendLicenseEmail(
  to: string,
  customerName: string,
  licenseKey: string,
  productName: string,
  maxDevices: number
): Promise<void> {
  const resend = getResend();
  if (!resend) return;

  const deviceWord = maxDevices === 1 ? 'device' : 'devices';

  const html = `
<!DOCTYPE html>
<html>
<body style="background:#030712;font-family:system-ui,Arial,sans-serif;color:#e2e8f0;padding:40px 20px;margin:0">
  <div style="max-width:560px;margin:0 auto">
    <div style="background:#e8a04d;height:4px;border-radius:2px;margin-bottom:32px"></div>
    <h1 style="color:#ffffff;font-size:24px;font-weight:700;margin:0 0 8px">Your license key is ready</h1>
    <p style="color:#94a3b8;font-size:15px;margin:0 0 28px">Hi ${customerName}, thanks for getting ${productName}.</p>
    <div style="background:#0f0f1a;border:1px solid rgba(255,255,255,0.1);border-radius:8px;padding:20px;margin-bottom:24px">
      <p style="color:#94a3b8;font-size:12px;font-weight:600;letter-spacing:0.08em;text-transform:uppercase;margin:0 0 8px">License Key (${maxDevices} ${deviceWord})</p>
      <code style="color:#e8a04d;font-size:13px;word-break:break-all;font-family:monospace">${licenseKey}</code>
    </div>
    <p style="color:#94a3b8;font-size:14px;line-height:1.6">
      Open Whisper Desk → Settings → License → Enter Key to activate.
    </p>
    <hr style="border-color:rgba(255,255,255,0.06);margin:32px 0">
    <p style="color:#475569;font-size:12px">Whisper Desk · whisperdesk.net</p>
  </div>
</body>
</html>`;

  try {
    await resend.emails.send({
      from: FROM_ADDRESS,
      to,
      subject: `Your ${productName} license key`,
      html,
    });
  } catch (err) {
    console.error('[email] sendLicenseEmail failed:', err);
  }
}

/**
 * Render and send sequence email N (1-indexed: 1–8) to `to`.
 * Called by the cron-send endpoint.
 */
export async function sendSequenceEmail(
  to: string,
  emailNumber: number,
  unsubscribeToken: string
): Promise<void> {
  const resend = getResend();
  if (!resend) return;

  const unsubscribeUrl = `https://whisperdesk.net/api/email/unsubscribe?token=${unsubscribeToken}`;
  const meta = SUBJECTS[emailNumber - 1];
  if (!meta) throw new Error(`No subject for email ${emailNumber}`);

  const html = await renderEmail(emailNumber, { unsubscribeUrl });

  const unsubscribeHeader =
    `<mailto:tips@whisperdesk.net?subject=unsubscribe>, ` +
    `<https://whisperdesk.net/api/email/unsubscribe?token=${unsubscribeToken}>`;

  try {
    await resend.emails.send({
      from: FROM_ADDRESS,
      to,
      subject: meta.subject,
      html,
      headers: {
        'List-Unsubscribe': unsubscribeHeader,
        'List-Unsubscribe-Post': 'List-Unsubscribe=One-Click',
      },
    });
  } catch (err) {
    console.error(`[email] sendSequenceEmail #${emailNumber} to ${to} failed:`, err);
    throw err; // Re-throw so cron-send skips the increment
  }
}
