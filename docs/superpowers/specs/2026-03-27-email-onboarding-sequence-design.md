# Email Onboarding Sequence — Design Spec
**Date:** 2026-03-27
**Status:** Approved

## Overview

A drip email sequence that enrolls new Whisper Desk users at download or first-run, then sends 8 feature-showcase emails over 24 days. Goal: convert trial users to paid subscribers by demonstrating features they may have missed during onboarding. Built with Resend API + React Email templates + a GCP Cloud Scheduler cron job.

---

## Email Capture

### Touch Point 1 — Download Page (Web)

Modify `landing-page/src/pages/download.astro`. Above the existing spinner, add an optional email capture card:

- Heading: "Get feature tips during your trial"
- Email input + "Notify me" button
- "Skip →" link below the button
- On submit: POST to `/api/email/subscribe`, then proceed with download redirect
- On skip: trigger download redirect immediately (no blocking)

**Timer interaction:** The existing `setTimeout(1200ms)` redirect must be cancelled when the email input receives focus (via `clearTimeout`). After the form submits successfully (or on skip), the redirect is triggered manually via `window.location.href = '/api/download'`. This ensures the timer never fires mid-entry.

### Touch Point 2 — First-Run Wizard (Desktop App)

Add one optional step at the end of `ui/first_run_setup.py`:

- Heading: "Want tips while you explore?"
- Subtext: "We'll send you 8 short emails showing off features most people miss."
- Email input + "Send me tips" button + "Skip" link
- On submit: fire-and-forget POST to `https://whisperdesk.net/api/email/subscribe` with `{ email, source: "app" }`
- No response handling needed — silent failure is acceptable

---

## Database

### New Turso Table — `email_sequence`

```sql
CREATE TABLE email_sequence (
  id                INTEGER PRIMARY KEY AUTOINCREMENT,
  email             TEXT UNIQUE NOT NULL,
  enrolled_at       DATETIME DEFAULT CURRENT_TIMESTAMP,
  emails_sent       INTEGER DEFAULT 0,   -- 0-8, tracks position; 8 = complete
  source            TEXT DEFAULT 'web',  -- 'web' | 'app'
  unsubscribed      BOOLEAN DEFAULT 0,
  unsubscribe_token TEXT UNIQUE NOT NULL
);

CREATE INDEX idx_email_sequence_email ON email_sequence(email);
CREATE INDEX idx_email_sequence_enrolled ON email_sequence(enrolled_at);
CREATE INDEX idx_email_sequence_unsubscribed ON email_sequence(unsubscribed);
```

Note: no `created_at` column — `enrolled_at` serves this purpose and is the field used for day-delta calculations in the cron.

Add to `db/schema.sql` and add lazy-creation in `lib/db.ts` as `ensureEmailSequenceTable()`, matching the pattern of `ensurePurchasesTable`.

---

## API Endpoints

### `POST /api/email/subscribe`

Accepts: `{ email: string, source?: "web" | "app" }`

- Validates email format; returns 400 on invalid (web only — app silently ignores)
- Generates a random `unsubscribe_token` (crypto.randomUUID)
- Upsert behaviour by case:
  - **Fresh user:** INSERT normally, `enrolled_at = NOW`, `emails_sent = 0`
  - **Partially through sequence** (`emails_sent < 8`, `unsubscribed = 0`): `INSERT OR IGNORE` — do nothing, they are already enrolled
  - **Completed sequence** (`emails_sent = 8`): do nothing — no re-enrollment
  - **Previously unsubscribed** (`unsubscribed = 1`): do nothing — respect their unsubscribe
- Also upserts into existing `signups` table for consistency (INSERT OR IGNORE)
- Returns `200` always — never surfaces errors to the user

### `GET /api/email/unsubscribe`

Query param: `?token=<unsubscribe_token>`

- Looks up row by token; returns 200 (no error) if token not found
- Sets `unsubscribed = 1`
- Returns an HTML confirmation page with `Content-Type: text/html` header explicitly set: "You've been unsubscribed from Whisper Desk tips."

### `POST /api/email/cron-send`

Protected by `X-Cron-Secret` header matched against `CRON_SECRET` env var. Returns 401 if missing/wrong.

**Logic:**
1. Query `email_sequence` where `unsubscribed = 0` AND `emails_sent < 8`, limited to **500 rows per invocation** (`LIMIT 500`) to stay within Cloud Run's 60s request timeout
2. For each row, compute days enrolled in JavaScript as:
   ```ts
   const days_enrolled = Math.floor((Date.now() - new Date(row.enrolled_at).getTime()) / 86400_000);
   // Date.now() → milliseconds; new Date(row.enrolled_at).getTime() → parses
   // SQLite's "YYYY-MM-DD HH:MM:SS" string to milliseconds; divide by 86,400,000 ms/day
   ```
3. Check if `days_enrolled >= SEND_SCHEDULE[emails_sent]` using the zero-indexed array:
   ```ts
   const SEND_SCHEDULE = [0, 3, 7, 10, 14, 17, 21, 24];
   // index = emails_sent value (number already sent)
   // SEND_SCHEDULE[0] = 0  → send email 1 on day 0
   // SEND_SCHEDULE[1] = 3  → send email 2 on day 3, etc.
   ```
4. If yes: render the next email template → attempt send via Resend → if send succeeds, increment `emails_sent`. If send fails, log error and skip increment (will retry next cron run)
5. Each row is processed independently in try/catch — one failure does not block others
6. Always return 200 with a JSON summary `{ sent: N, skipped: N, errors: N }`

Note: With the 500-row cap, if the list grows beyond 500 subscribers due for a send on the same day, remaining rows will be picked up on the next daily run. This is acceptable for this scale.

---

## `lib/email.ts`

Create `landing-page/src/lib/email.ts` as part of this work. This file is already imported by `src/pages/api/webhooks/stripe.ts` as a dead import (`sendLicenseEmail`). It must export:

- `sendLicenseEmail(to: string, customerName: string, licenseKey: string, productName: string, maxDevices: number): Promise<void>` — sends the license delivery email on purchase. This exact 5-argument signature is required by the Stripe webhook, which calls it as:
  ```ts
  await sendLicenseEmail(email, customerName, licenseKey, productName, maxDevices);
  await sendLicenseEmail(email, 'Subscriber', licenseKey, 'WhisperDesk Monthly (Renewal)', 1);
  ```
- `sendSequenceEmail(to: string, emailNumber: number, unsubscribeToken: string): Promise<void>` — renders and sends a sequence email via Resend (used by cron-send)

Both functions read `RESEND_API_KEY` via `process.env.RESEND_API_KEY || import.meta.env.RESEND_API_KEY || ''` (matching the dual-source pattern in stripe.ts). If the key is empty, log a clear warning (`console.error('[email] RESEND_API_KEY not set — email not sent')`) and return early rather than throwing, so missing config is observable in Cloud Run logs without crashing the request.

---

## Email Templates

### Tech Stack

- `react`, `react-dom` — React runtime (required by react-email)
- `@astrojs/react` — Astro React integration (add to `astro.config.mjs` integrations)
- `react-email` + `@react-email/components` — template rendering
- `resend` — sending API
- Templates rendered server-side via `renderAsync()` to HTML string at send time

Add to `astro.config.mjs` integrations array with no special filter options:
```ts
import react from '@astrojs/react';
// in defineConfig:
integrations: [react()],
```
All email `.tsx` files live in `src/emails/` which is outside `src/pages/` — Astro will not treat them as routes. No `include` filter is needed.

### File Layout

```
landing-page/src/emails/
  components/
    EmailLayout.tsx        ← shared header/footer wrapper
    TipCard.tsx            ← quick tip box with hotkey badge + amber left border
    VideoPlaceholder.tsx   ← dark card with play button overlay
  sequences/
    email-01-welcome.tsx
    email-02-clipboard.tsx
    email-03-scratchpad.tsx
    email-04-vocabulary.tsx
    email-05-snippets.tsx
    email-06-commands.tsx
    email-07-obsidian.tsx
    email-08-upgrade.tsx
  render.ts                ← renderEmail(n: number, data: EmailData) → Promise<string>
  subjects.ts              ← SUBJECTS array: subject line + preview text for each email (0-indexed)
landing-page/src/lib/
  email.ts                 ← sendLicenseEmail + sendSequenceEmail (uses render.ts + Resend)
```

### Design Tokens

- Background: `#030712`
- Card background: `#0f0f1a`
- Border: `rgba(255,255,255,0.08)`
- Accent: `#e8a04d` (amber — matches whisperdesk.net)
- Body text: `#94a3b8`
- Heading text: `#ffffff`
- Font: system-ui stack (email-safe)

### Email Structure (every email)

1. **Header** — Whisper Desk logo + amber accent top bar
2. **Quick Tip box** — amber left border card, hotkey badge (e.g. `F1`), 2-3 sentences
3. **Divider** — subtle `rgba(255,255,255,0.06)` line
4. **Wow Feature headline** — large white text, 1 line
5. **Video placeholder** — dark card, play button icon, caption "Watch the 60-second walkthrough". Positioned here to be above the fold.
6. **Wow Feature description** — 3-4 sentences below the video
7. **Footer** — "You're receiving this because you downloaded Whisper Desk." + unsubscribe link

### VideoPlaceholder Component

```tsx
// TODO: replace href with real YouTube URL when video is recorded
// Use whisperdesk.net as fallback so the link is always functional
<VideoPlaceholder
  href="https://whisperdesk.net"
  caption="Watch the 60-second walkthrough"
/>
```

Renders as a `700×394` dark card (`background: #0f0f1a`, `border-radius: 12px`) with a centered white circle play button. Entire card is a link. Default `href` is `https://whisperdesk.net` — never `#`, which breaks in email clients.

---

## Unsubscribe Compliance

- Every email footer includes: `Unsubscribe from these tips`
- Link: `https://whisperdesk.net/api/email/unsubscribe?token=<token>`
- Token is generated at enrollment, stored in `email_sequence.unsubscribe_token`
- Unsubscribe is instant and permanent (no re-subscribe flow)
- All Resend sends include the `List-Unsubscribe` header in RFC 8058 format:
  ```
  List-Unsubscribe: <mailto:tips@whisperdesk.net?subject=unsubscribe>, <https://whisperdesk.net/api/email/unsubscribe?token=TOKEN>
  List-Unsubscribe-Post: List-Unsubscribe=One-Click
  ```
  This enables one-click unsubscribe in Gmail and Apple Mail.

---

## The 8-Email Sequence

The trial length is 30 days. Email 8 is sent on day 24, leaving 6 days remaining — this is hardcoded copy ("your trial ends in 6 days"), not computed dynamically.

### Email 1 — Day 0 — Welcome
- **Subject:** "You're in — here's how to start talking to your PC"
- **Preview text:** "Press F1, speak, done. Plus: ask your PC anything."
- **Quick Tip:** Press **F1** to begin dictation. Speak naturally. Press F1 again to transcribe. That's it.
- **Wow:** Always-On Q&A — Whisper Desk listens continuously for questions. Ask "Where is Azerbaijan?" or "How far away is the moon?" and get the answer spoken back instantly. No typing. No browser. Just ask.

### Email 2 — Day 3
- **Subject:** "Never lose a dictation again (press F2)"
- **Preview text:** "Every transcription saved automatically. Plus: set reminders by voice."
- **Quick Tip:** Press **F2** to open the clipboard palette. Every transcription you've ever made is saved here, searchable, and ready to re-paste.
- **Wow:** Voice Reminders & Timers — say "remind me to call John at 3pm" or "set a 25-minute timer" and Whisper Desk handles it. No app switching required.

### Email 3 — Day 7
- **Subject:** "Your floating notepad (F3) + weather by voice"
- **Preview text:** "A notepad that follows you everywhere. Plus: ask about the weather."
- **Quick Tip:** Press **F3** to open the scratch pad — a floating notepad you can dictate into any time, from any app.
- **Wow:** Weather & Facts by Voice — ask "what's the weather this Thursday?" or "how tall is the Eiffel Tower?" and get the answer spoken back to you.

### Email 4 — Day 10
- **Subject:** "Fix a bad transcription in 15 seconds"
- **Preview text:** "Teach Whisper Desk your words once — it remembers forever."
- **Quick Tip:** Vocabulary Auto-Correction — when you spot a mis-transcribed word, highlight it and hit Correct. Whisper Desk learns your vocabulary. Takes 15 seconds, works forever after.
- **Wow:** Open, Navigate & Search the Web by Voice — say "open YouTube and search for lo-fi beats" or "go to gmail.com" and watch it happen. Full browser control by voice.

### Email 5 — Day 14
- **Subject:** "Say one word, type a whole paragraph"
- **Preview text:** "Snippets expand trigger words into full text blocks. Plus: travel time by voice."
- **Quick Tip:** Snippets — assign a short trigger word to any block of text. Say "command signature" and your full email signature appears instantly.
- **Wow:** Navigation & Travel Time by Voice — ask "how long to drive to Pike Place Market?" and get a real-time answer spoken back. No phone, no maps app.

### Email 6 — Day 17
- **Subject:** "Your voice now has a command prompt"
- **Preview text:** "47 built-in voice commands. Hands-free control of your whole PC."
- **Quick Tip:** Say "command" before any action name to trigger it — "command new tab", "command copy", "command open settings".
- **Wow:** Single Voice Commands — a tour of the most useful built-in commands: open apps, control windows, paste clipboard entries, and more. All hands-free.

### Email 7 — Day 21
- **Subject:** "Chain voice commands like a pro"
- **Preview text:** "Multiple actions in one sentence. The most powerful feature you haven't tried."
- **Quick Tip:** Obsidian Integration — voice notes go straight to your Obsidian vault. Just dictate and it appears in the right folder automatically.
- **Wow:** Voice Command Chaining — say "command insert greeting and then open browser" to execute multiple actions in a single breath. Build your own voice macros by chaining any commands with "and then".

### Email 8 — Day 24
- **Subject:** "6 days left — here's what you'd be keeping"
- **Preview text:** "Don't lose your vocabulary corrections, snippets, and commands."
- **Quick Tip:** Quick recap — F1 to dictate, F2 for clipboard history, F3 for scratch pad. Three keys, total control.
- **Wow:** SMS Texting by Voice from Your PC — dictate and send text messages without touching your phone. Plus: your trial ends in 6 days. Everything you've set up (vocabulary corrections, snippets, voice commands) stays with the paid version. Upgrade CTA button.

---

## Infrastructure

### Dependencies (add to `landing-page/package.json`)

```
react
react-dom
@astrojs/react
react-email
@react-email/components
resend
```

Add `@astrojs/react` to the integrations array in `astro.config.mjs`.

Remove `nodemailer` and `@types/nodemailer` — replaced by Resend.

### Environment Variables (GCP Secret Manager)

| Secret name      | Description                               |
|------------------|-------------------------------------------|
| `RESEND_API_KEY` | Resend API key from resend.com dashboard  |
| `CRON_SECRET`    | Random UUID shared with Cloud Scheduler   |

Add both to the Cloud Run service's environment via GCP Secret Manager, following the existing pattern for `STRIPE_SECRET_KEY`.

### From Address

`tips@whisperdesk.net` — must be verified as a sending domain in the Resend dashboard before first send.

### GCP Cloud Scheduler Job

- **Schedule:** `0 9 * * *` (9am UTC daily)
- **Target:** `POST https://whisperdesk.net/api/email/cron-send`
- **Headers:** `X-Cron-Secret: <CRON_SECRET>`, `Content-Type: application/json`
- **Body:** `{}`
- **Retry:** 3 attempts on failure

---

## Out of Scope

- Email open/click tracking (can be added later via Resend webhooks)
- A/B testing subject lines
- Re-engagement emails after sequence ends
- In-app email management UI
