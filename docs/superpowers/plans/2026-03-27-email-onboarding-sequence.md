# Email Onboarding Sequence — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build an 8-email drip sequence that captures emails at download/first-run and sends feature-showcase emails over 24 days to convert trial users.

**Architecture:** React Email templates rendered server-side → sent via Resend API. Turso SQLite tracks subscribers. GCP Cloud Scheduler fires a daily cron endpoint. Two optional capture points: download page (web) and first-run wizard (desktop app).

**Tech Stack:** Astro 5, React Email + @react-email/components, Resend SDK, Turso (@libsql/client), PyQt6 (desktop wizard step), Node.js crypto (Ed25519 license signing)

**Spec:** `docs/superpowers/specs/2026-03-27-email-onboarding-sequence-design.md`

---

## File Map

### New Files
| Path | Purpose |
|------|---------|
| `landing-page/src/lib/db.ts` | Turso client singleton + all `ensure*Table` helpers |
| `landing-page/src/lib/license.ts` | Ed25519 sign/verify, `getPrivateKey`, constants |
| `landing-page/src/lib/email.ts` | `sendLicenseEmail` + `sendSequenceEmail` |
| `landing-page/src/emails/components/EmailLayout.tsx` | Shared dark header/footer wrapper |
| `landing-page/src/emails/components/TipCard.tsx` | Amber-bordered quick tip card |
| `landing-page/src/emails/components/VideoPlaceholder.tsx` | Dark card with play button |
| `landing-page/src/emails/subjects.ts` | Subject lines + preview text (0-indexed array) |
| `landing-page/src/emails/sequences/email-01-welcome.tsx` | Email 1 template |
| `landing-page/src/emails/sequences/email-02-clipboard.tsx` | Email 2 template |
| `landing-page/src/emails/sequences/email-03-scratchpad.tsx` | Email 3 template |
| `landing-page/src/emails/sequences/email-04-vocabulary.tsx` | Email 4 template |
| `landing-page/src/emails/sequences/email-05-snippets.tsx` | Email 5 template |
| `landing-page/src/emails/sequences/email-06-commands.tsx` | Email 6 template |
| `landing-page/src/emails/sequences/email-07-obsidian.tsx` | Email 7 template |
| `landing-page/src/emails/sequences/email-08-upgrade.tsx` | Email 8 template |
| `landing-page/src/emails/render.ts` | `renderEmail(n, data)` → HTML string |
| `landing-page/src/pages/api/email/subscribe.ts` | POST — enroll subscriber |
| `landing-page/src/pages/api/email/unsubscribe.ts` | GET — one-click unsubscribe |
| `landing-page/src/pages/api/email/cron-send.ts` | POST — cron-triggered batch send |

### Modified Files
| Path | Change |
|------|--------|
| `landing-page/package.json` | Add react/react-dom/@astrojs/react/react-email/@react-email/components/resend; remove nodemailer/@types/nodemailer |
| `landing-page/astro.config.mjs` | Add `react()` integration |
| `landing-page/src/pages/download.astro` | Add optional email capture form above spinner |
| `ui/first_run_setup.py` | Add optional email step as page 2 of wizard stack |

---

## Task 1: Install Dependencies & Configure Astro

**Files:**
- Modify: `landing-page/package.json`
- Modify: `landing-page/astro.config.mjs`

- [ ] **Step 1: Update package.json dependencies**

In `landing-page/package.json`, replace the `dependencies` and `devDependencies` sections:

```json
{
  "dependencies": {
    "@astrojs/node": "^9.5.2",
    "@astrojs/react": "^4.2.0",
    "@astrojs/sitemap": "^3.7.0",
    "@libsql/client": "^0.17.0",
    "@react-email/components": "^0.0.35",
    "@tailwindcss/typography": "^0.5.16",
    "@tailwindcss/vite": "^4.2.1",
    "astro": "^5.17.1",
    "react": "^18.3.1",
    "react-dom": "^18.3.1",
    "react-email": "~3.0.7",
    "resend": "^4.5.2",
    "stripe": "^20.3.1",
    "tailwindcss": "^4.2.1"
  },
  "devDependencies": {
    "@types/node": "^25.2.1",
    "@types/react": "^18.3.1",
    "@types/react-dom": "^18.3.1"
  }
}
```

- [ ] **Step 2: Add React integration to astro.config.mjs**

Replace the contents of `landing-page/astro.config.mjs`:

```ts
// @ts-check
import { defineConfig } from 'astro/config';
import node from '@astrojs/node';
import react from '@astrojs/react';
import sitemap from '@astrojs/sitemap';
import tailwindcss from '@tailwindcss/vite';

export default defineConfig({
  site: 'https://whisperdesk.net',
  output: 'server',
  adapter: node({ mode: 'standalone' }),
  integrations: [
    react(),
    sitemap({
      filter: (page) => !page.includes('/admin/') && !page.includes('/api/'),
      changefreq: 'weekly',
      priority: 0.7,
    }),
  ],
  vite: {
    plugins: [tailwindcss()],
  },
  server: { port: 3000 },
});
```

- [ ] **Step 3: Install dependencies**

```bash
cd landing-page && npm install
```

Expected: installs without errors.

- [ ] **Step 4: Commit**

```bash
git add landing-page/package.json landing-page/astro.config.mjs landing-page/package-lock.json
git commit -m "feat(email): add react-email, resend deps; configure Astro React integration"
```

---

## Task 2: Create lib/db.ts

This file is a dead import blocker — multiple existing API routes (`stripe.ts`, `track.ts`, `license/*.ts`, `admin/index.astro`, etc.) import from `../../../lib/db` but the file doesn't exist. Build will fail without it.

**Note on `db/schema.sql`:** The spec mentions updating `db/schema.sql` but that file does not exist in this project. The project uses lazy table creation via `ensure*Table()` helpers. No schema file needs to be created — the helpers in this task are sufficient.

**Files:**
- Create: `landing-page/src/lib/db.ts`

- [ ] **Step 1: Create `landing-page/src/lib/db.ts`**

```ts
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
  // Add indexes for cron query performance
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
```

- [ ] **Step 2: Run build to verify no import errors**

```bash
cd landing-page && npm run build 2>&1 | head -40
```

Expected: build proceeds further than before (db.ts no longer missing).

- [ ] **Step 3: Commit**

```bash
git add landing-page/src/lib/db.ts
git commit -m "feat(email): create lib/db.ts — Turso client + all table helpers"
```

---

## Task 3: Create lib/license.ts

Another dead import blocker. Required by `stripe.ts`, `bind-device.ts`. Implements Ed25519 license creation/verification matching the Python `core/licensing.py` format exactly.

**Files:**
- Create: `landing-page/src/lib/license.ts`

**License format (must match Python):**
- Payload: compact JSON with sorted keys: `{email, issued, max_devices, type, v}` (+ optional `device`, `expires`)
- Signature: Ed25519 signature of payload bytes
- Combined: `base64url(payloadBytes + '.' + base64(signature))`

- [ ] **Step 1: Create `landing-page/src/lib/license.ts`**

```ts
import crypto from 'crypto';

export const LICENSE_VERSION = 2;
export const SUBSCRIPTION_VALIDITY_DAYS = 35;

// Public key embedded in the desktop app (DER SubjectPublicKeyInfo, base64)
// Matches core/licensing.py and MEMORY.md
export const PUBLIC_KEY_PEM = `-----BEGIN PUBLIC KEY-----
MCowBQYDK2VwAyEAMUgNp15OVwOZySe4UEAzYQPryPQiyBBFxrLA9ApZBdM=
-----END PUBLIC KEY-----`;

/**
 * Read the Ed25519 private key from env. Key is stored in GCP Secret Manager
 * as `LICENSE_PRIVATE_KEY` — base64-encoded PEM (PKCS8 format).
 */
export function getPrivateKey(): string | null {
  const b64 =
    process.env.LICENSE_PRIVATE_KEY ||
    (import.meta as any).env?.LICENSE_PRIVATE_KEY ||
    '';
  if (!b64) return null;
  return Buffer.from(b64, 'base64').toString('utf8');
}

/**
 * Create a signed license key matching Python's core/licensing.py format.
 *
 * @param email          Customer email (lowercased)
 * @param privateKeyPem  Ed25519 private key in PKCS8 PEM format
 * @param deviceFingerprint  Null for unbound activation code, string for device-bound
 * @param maxDevices     Max devices this license allows
 * @param licenseType    'lifetime' | 'subscription'
 * @returns base64url-encoded license key string
 */
export function createLicense(
  email: string,
  privateKeyPem: string,
  deviceFingerprint: string | null,
  maxDevices: number = 1,
  licenseType: string = 'lifetime'
): string {
  const now = new Date();
  const issued = now.toISOString().split('T')[0]; // 'YYYY-MM-DD'

  const data: Record<string, unknown> = {
    email: email.toLowerCase().trim(),
    issued,
    max_devices: maxDevices,
    type: licenseType,
    v: LICENSE_VERSION,
  };

  if (licenseType === 'subscription') {
    const expiresDate = new Date(now.getTime() + SUBSCRIPTION_VALIDITY_DAYS * 86_400_000);
    data.expires = expiresDate.toISOString().split('T')[0];
  }

  if (deviceFingerprint) {
    data.device = deviceFingerprint;
  }

  // Compact JSON with sorted keys — must match Python's json.dumps(..., sort_keys=True, separators=(',',':'))
  const sortedData = Object.fromEntries(
    Object.entries(data).sort(([a], [b]) => a.localeCompare(b))
  );
  const dataJson = JSON.stringify(sortedData);
  const dataBytes = Buffer.from(dataJson, 'utf8');

  // Sign with Ed25519 — crypto.sign(null, ...) uses the key's native algorithm
  const signature = crypto.sign(null, dataBytes, privateKeyPem);

  // Combined: dataBytes + '.' + base64(signature)
  const combined = Buffer.concat([
    dataBytes,
    Buffer.from('.'),
    Buffer.from(signature.toString('base64')),
  ]);

  return combined.toString('base64url');
}

/**
 * Verify a license key. Returns [isValid, parsedData, errorMessage].
 *
 * @param licenseKey   base64url-encoded license string
 * @param publicKeyPem Ed25519 public key in PEM format
 */
export function verifyLicense(
  licenseKey: string,
  publicKeyPem: string
): [boolean, Record<string, unknown> | null, string | null] {
  try {
    const combined = Buffer.from(licenseKey, 'base64url');

    // Find last '.' separator
    const dotIdx = combined.lastIndexOf(46); // ASCII '.'
    if (dotIdx === -1) return [false, null, 'Invalid license format'];

    const dataBytes = combined.subarray(0, dotIdx);
    const sigB64 = combined.subarray(dotIdx + 1).toString('utf8');
    const signature = Buffer.from(sigB64, 'base64');

    const isValid = crypto.verify(null, dataBytes, publicKeyPem, signature);
    if (!isValid) return [false, null, 'Invalid signature'];

    const data = JSON.parse(dataBytes.toString('utf8')) as Record<string, unknown>;
    return [true, data, null];
  } catch (e) {
    return [false, null, String(e)];
  }
}
```

- [ ] **Step 2: Run build to verify**

```bash
cd landing-page && npm run build 2>&1 | head -40
```

Expected: build continues further (license.ts no longer missing).

- [ ] **Step 3: Commit**

```bash
git add landing-page/src/lib/license.ts
git commit -m "feat(email): create lib/license.ts — Ed25519 sign/verify matching Python format"
```

---

## Task 4: Create Email Template Components

Three shared components used by all 8 email templates.

**Files:**
- Create: `landing-page/src/emails/components/EmailLayout.tsx`
- Create: `landing-page/src/emails/components/TipCard.tsx`
- Create: `landing-page/src/emails/components/VideoPlaceholder.tsx`

**Design tokens:** bg `#030712`, card bg `#0f0f1a`, border `rgba(255,255,255,0.08)`, accent `#e8a04d`, body text `#94a3b8`, heading text `#ffffff`

- [ ] **Step 1: Create `landing-page/src/emails/components/EmailLayout.tsx`**

```tsx
import {
  Html,
  Head,
  Body,
  Container,
  Section,
  Text,
  Link,
  Preview,
  Font,
} from '@react-email/components';
import * as React from 'react';

interface EmailLayoutProps {
  previewText: string;
  unsubscribeUrl: string;
  children: React.ReactNode;
}

export function EmailLayout({ previewText, unsubscribeUrl, children }: EmailLayoutProps) {
  return (
    <Html lang="en">
      <Head>
        <Font
          fontFamily="system-ui"
          fallbackFontFamily={['Arial', 'sans-serif']}
          webFont={undefined}
          fontWeight={400}
          fontStyle="normal"
        />
      </Head>
      <Preview>{previewText}</Preview>
      <Body style={body}>
        {/* Amber accent top bar */}
        <Section style={accentBar} />

        <Container style={container}>
          {/* Logo header */}
          <Section style={header}>
            <Text style={logoText}>Whisper Desk</Text>
          </Section>

          {/* Email body content */}
          {children}

          {/* Footer */}
          <Section style={footer}>
            <Text style={footerText}>
              You're receiving this because you downloaded Whisper Desk.{' '}
              <Link href={unsubscribeUrl} style={unsubLink}>
                Unsubscribe from these tips
              </Link>
            </Text>
          </Section>
        </Container>
      </Body>
    </Html>
  );
}

// ── Styles ──────────────────────────────────────────────────────────────────

const body: React.CSSProperties = {
  backgroundColor: '#030712',
  fontFamily: 'system-ui, -apple-system, Arial, sans-serif',
  margin: 0,
  padding: 0,
};

const accentBar: React.CSSProperties = {
  backgroundColor: '#e8a04d',
  height: '4px',
  width: '100%',
};

const container: React.CSSProperties = {
  maxWidth: '600px',
  margin: '0 auto',
  padding: '0 24px 40px',
};

const header: React.CSSProperties = {
  padding: '24px 0 20px',
  borderBottom: '1px solid rgba(255,255,255,0.06)',
  marginBottom: '32px',
};

const logoText: React.CSSProperties = {
  color: '#ffffff',
  fontSize: '20px',
  fontWeight: '700',
  margin: 0,
  letterSpacing: '-0.025em',
};

const footer: React.CSSProperties = {
  marginTop: '40px',
  paddingTop: '24px',
  borderTop: '1px solid rgba(255,255,255,0.06)',
};

const footerText: React.CSSProperties = {
  color: '#475569',
  fontSize: '12px',
  lineHeight: '1.5',
  margin: 0,
};

const unsubLink: React.CSSProperties = {
  color: '#475569',
  textDecoration: 'underline',
};
```

- [ ] **Step 2: Create `landing-page/src/emails/components/TipCard.tsx`**

```tsx
import { Section, Text } from '@react-email/components';
import * as React from 'react';

interface TipCardProps {
  hotkey: string;       // e.g. "F1", "F2", "F3"
  title: string;        // e.g. "Start dictating"
  description: string;  // 2-3 sentences
}

export function TipCard({ hotkey, title, description }: TipCardProps) {
  return (
    <Section style={card}>
      <Section style={cardInner}>
        <Text style={label}>Quick Tip</Text>
        <Section style={row}>
          <Text style={badge}>{hotkey}</Text>
          <Text style={titleStyle}>{title}</Text>
        </Section>
        <Text style={desc}>{description}</Text>
      </Section>
    </Section>
  );
}

const card: React.CSSProperties = {
  backgroundColor: '#0f0f1a',
  border: '1px solid rgba(255,255,255,0.08)',
  borderLeft: '3px solid #e8a04d',
  borderRadius: '8px',
  marginBottom: '28px',
};

const cardInner: React.CSSProperties = {
  padding: '16px 20px',
};

const label: React.CSSProperties = {
  color: '#e8a04d',
  fontSize: '11px',
  fontWeight: '600',
  letterSpacing: '0.08em',
  textTransform: 'uppercase',
  margin: '0 0 10px',
};

// Note: no flexbox — Outlook (2016/2019/365) does not render CSS flex.
// Use inline-block + vertical-align for the badge+title row instead.
const row: React.CSSProperties = {
  marginBottom: '8px',
};

const badge: React.CSSProperties = {
  display: 'inline-block',
  verticalAlign: 'middle',
  backgroundColor: 'rgba(232,160,77,0.15)',
  border: '1px solid rgba(232,160,77,0.3)',
  borderRadius: '6px',
  color: '#e8a04d',
  fontSize: '13px',
  fontWeight: '700',
  fontFamily: 'monospace',
  padding: '2px 8px',
  marginRight: '10px',
};

const titleStyle: React.CSSProperties = {
  display: 'inline-block',
  verticalAlign: 'middle',
  color: '#ffffff',
  fontSize: '15px',
  fontWeight: '600',
  margin: 0,
};

const desc: React.CSSProperties = {
  color: '#94a3b8',
  fontSize: '14px',
  lineHeight: '1.6',
  margin: 0,
};
```

- [ ] **Step 3: Create `landing-page/src/emails/components/VideoPlaceholder.tsx`**

```tsx
import { Section, Link, Text } from '@react-email/components';
import * as React from 'react';

interface VideoPlaceholderProps {
  // TODO: replace with real YouTube URL when video is recorded
  // Default is whisperdesk.net so the link is always functional
  href?: string;
  caption?: string;
}

export function VideoPlaceholder({
  href = 'https://whisperdesk.net',
  caption = 'Watch the 60-second walkthrough',
}: VideoPlaceholderProps) {
  return (
    <Section style={wrapper}>
      <Link href={href} style={link}>
        <Section style={card}>
          {/* Play button circle */}
          <Section style={playCircle}>
            {/* Triangle (▶) rendered as text for email client compatibility */}
            <Text style={playIcon}>▶</Text>
          </Section>
        </Section>
      </Link>
      <Text style={captionStyle}>{caption}</Text>
    </Section>
  );
}

const wrapper: React.CSSProperties = {
  marginBottom: '28px',
};

const link: React.CSSProperties = {
  display: 'block',
  textDecoration: 'none',
};

// Note: no flexbox — Outlook (2016/2019/365) does not render CSS flex.
// Use padding + text-align for centering, margin: '0 auto' for the circle.
const card: React.CSSProperties = {
  backgroundColor: '#0f0f1a',
  border: '1px solid rgba(255,255,255,0.08)',
  borderRadius: '12px',
  padding: '80px 0',
  width: '100%',
  textAlign: 'center',
};

const playCircle: React.CSSProperties = {
  width: '64px',
  height: '64px',
  backgroundColor: 'rgba(255,255,255,0.12)',
  border: '2px solid rgba(255,255,255,0.25)',
  borderRadius: '50%',
  margin: '0 auto',
  display: 'block',
};

const playIcon: React.CSSProperties = {
  color: '#ffffff',
  fontSize: '22px',
  margin: '0',
  paddingLeft: '4px', // optical centering for triangle
  textAlign: 'center',
  lineHeight: '64px',
};

const captionStyle: React.CSSProperties = {
  color: '#64748b',
  fontSize: '13px',
  textAlign: 'center',
  marginTop: '8px',
};
```

- [ ] **Step 4: Commit**

```bash
git add landing-page/src/emails/
git commit -m "feat(email): add EmailLayout, TipCard, VideoPlaceholder components"
```

---

## Task 5: Create subjects.ts + render.ts

- [ ] **Step 1: Create `landing-page/src/emails/subjects.ts`**

```ts
export interface EmailMeta {
  subject: string;
  previewText: string;
}

// 0-indexed. subjects[0] = Email 1 (day 0), subjects[7] = Email 8 (day 24)
export const SUBJECTS: EmailMeta[] = [
  {
    subject: "You're in — here's how to start talking to your PC",
    previewText: "Press F1, speak, done. Plus: ask your PC anything.",
  },
  {
    subject: "Never lose a dictation again (press F2)",
    previewText: "Every transcription saved automatically. Plus: set reminders by voice.",
  },
  {
    subject: "Your floating notepad (F3) + weather by voice",
    previewText: "A notepad that follows you everywhere. Plus: ask about the weather.",
  },
  {
    subject: "Fix a bad transcription in 15 seconds",
    previewText: "Teach Whisper Desk your words once — it remembers forever.",
  },
  {
    subject: "Say one word, type a whole paragraph",
    previewText: "Snippets expand trigger words into full text blocks. Plus: travel time by voice.",
  },
  {
    subject: "Your voice now has a command prompt",
    previewText: "47 built-in voice commands. Hands-free control of your whole PC.",
  },
  {
    subject: "Chain voice commands like a pro",
    previewText: "Multiple actions in one sentence. The most powerful feature you haven't tried.",
  },
  {
    subject: "6 days left — here's what you'd be keeping",
    previewText: "Don't lose your vocabulary corrections, snippets, and commands.",
  },
];
```

- [ ] **Step 2: Create `landing-page/src/emails/render.ts`**

```ts
import { renderAsync } from '@react-email/components';
import * as React from 'react';

export interface EmailData {
  unsubscribeUrl: string;
}

/**
 * Render email template N (1-indexed: 1–8) to an HTML string.
 */
export async function renderEmail(n: number, data: EmailData): Promise<string> {
  // Dynamic import keeps each template out of the main bundle
  const modules: Record<number, () => Promise<{ default: React.ComponentType<EmailData> }>> = {
    1: () => import('./sequences/email-01-welcome'),
    2: () => import('./sequences/email-02-clipboard'),
    3: () => import('./sequences/email-03-scratchpad'),
    4: () => import('./sequences/email-04-vocabulary'),
    5: () => import('./sequences/email-05-snippets'),
    6: () => import('./sequences/email-06-commands'),
    7: () => import('./sequences/email-07-obsidian'),
    8: () => import('./sequences/email-08-upgrade'),
  };

  const loader = modules[n];
  if (!loader) throw new Error(`Unknown email number: ${n}`);

  const { default: Template } = await loader();
  return renderAsync(React.createElement(Template, data));
}
```

- [ ] **Step 3: Commit**

```bash
git add landing-page/src/emails/subjects.ts landing-page/src/emails/render.ts
git commit -m "feat(email): add subjects.ts and render.ts helper"
```

---

## Task 6: Create Email Sequence Templates (Emails 1–4)

Each template follows the same structure: `EmailLayout` → `TipCard` → `Hr` → wow feature headline → `VideoPlaceholder` → description text.

**Files:**
- Create: `landing-page/src/emails/sequences/email-01-welcome.tsx`
- Create: `landing-page/src/emails/sequences/email-02-clipboard.tsx`
- Create: `landing-page/src/emails/sequences/email-03-scratchpad.tsx`
- Create: `landing-page/src/emails/sequences/email-04-vocabulary.tsx`

- [ ] **Step 1: Create `email-01-welcome.tsx`**

```tsx
import { Section, Text, Heading, Hr } from '@react-email/components';
import * as React from 'react';
import { EmailLayout } from '../components/EmailLayout';
import { TipCard } from '../components/TipCard';
import { VideoPlaceholder } from '../components/VideoPlaceholder';
import type { EmailData } from '../render';

export default function Email01Welcome({ unsubscribeUrl }: EmailData) {
  return (
    <EmailLayout
      previewText="Press F1, speak, done. Plus: ask your PC anything."
      unsubscribeUrl={unsubscribeUrl}
    >
      <TipCard
        hotkey="F1"
        title="Start dictating instantly"
        description="Press F1 to begin recording. Speak naturally. Press F1 again to transcribe. That's it — your words appear wherever your cursor is."
      />

      <Hr style={divider} />

      <Heading style={wowHeadline}>Always-On Q&amp;A</Heading>

      <VideoPlaceholder href="https://whisperdesk.net" />

      <Text style={wowDesc}>
        Whisper Desk listens continuously for questions — no hotkey needed. Ask "Where is Azerbaijan?" or
        "How far away is the moon?" and get the answer spoken back to you instantly. No typing, no
        browser, no switching apps. Just ask.
      </Text>

      <Text style={wowDesc}>
        Try it now: press F1, ask any factual question, and press F1 again.
      </Text>
    </EmailLayout>
  );
}

const divider: React.CSSProperties = {
  borderColor: 'rgba(255,255,255,0.06)',
  margin: '28px 0',
};

const wowHeadline: React.CSSProperties = {
  color: '#ffffff',
  fontSize: '26px',
  fontWeight: '700',
  letterSpacing: '-0.025em',
  margin: '0 0 20px',
};

const wowDesc: React.CSSProperties = {
  color: '#94a3b8',
  fontSize: '15px',
  lineHeight: '1.7',
  margin: '0 0 16px',
};
```

- [ ] **Step 2: Create `email-02-clipboard.tsx`**

```tsx
import { Section, Text, Heading, Hr } from '@react-email/components';
import * as React from 'react';
import { EmailLayout } from '../components/EmailLayout';
import { TipCard } from '../components/TipCard';
import { VideoPlaceholder } from '../components/VideoPlaceholder';
import type { EmailData } from '../render';

export default function Email02Clipboard({ unsubscribeUrl }: EmailData) {
  return (
    <EmailLayout
      previewText="Every transcription saved automatically. Plus: set reminders by voice."
      unsubscribeUrl={unsubscribeUrl}
    >
      <TipCard
        hotkey="F2"
        title="Open clipboard history"
        description="Press F2 to open the clipboard palette. Every transcription you've ever made is saved here, searchable, and ready to re-paste — even if you closed the app."
      />

      <Hr style={divider} />

      <Heading style={wowHeadline}>Voice Reminders &amp; Timers</Heading>

      <VideoPlaceholder href="https://whisperdesk.net" />

      <Text style={wowDesc}>
        Say "remind me to call John at 3pm" or "set a 25-minute timer" and Whisper Desk handles it.
        No app switching, no typing the event. Your voice sets it up in the time it takes to say it.
      </Text>

      <Text style={wowDesc}>
        Works for everything from Pomodoro timers to deadline reminders. Try it right now.
      </Text>
    </EmailLayout>
  );
}

const divider: React.CSSProperties = { borderColor: 'rgba(255,255,255,0.06)', margin: '28px 0' };
const wowHeadline: React.CSSProperties = { color: '#ffffff', fontSize: '26px', fontWeight: '700', letterSpacing: '-0.025em', margin: '0 0 20px' };
const wowDesc: React.CSSProperties = { color: '#94a3b8', fontSize: '15px', lineHeight: '1.7', margin: '0 0 16px' };
```

- [ ] **Step 3: Create `email-03-scratchpad.tsx`**

```tsx
import { Text, Heading, Hr } from '@react-email/components';
import * as React from 'react';
import { EmailLayout } from '../components/EmailLayout';
import { TipCard } from '../components/TipCard';
import { VideoPlaceholder } from '../components/VideoPlaceholder';
import type { EmailData } from '../render';

export default function Email03Scratchpad({ unsubscribeUrl }: EmailData) {
  return (
    <EmailLayout
      previewText="A notepad that follows you everywhere. Plus: ask about the weather."
      unsubscribeUrl={unsubscribeUrl}
    >
      <TipCard
        hotkey="F3"
        title="Open the floating scratch pad"
        description="Press F3 to open a floating notepad you can dictate into from any app. It stays on top and follows you everywhere — perfect for capturing thoughts mid-task."
      />

      <Hr style={divider} />

      <Heading style={wowHeadline}>Weather &amp; Facts by Voice</Heading>

      <VideoPlaceholder href="https://whisperdesk.net" />

      <Text style={wowDesc}>
        Ask "what's the weather this Thursday?" or "how tall is the Eiffel Tower?" and get the
        answer spoken back to you in seconds. No browser, no tab switch, no typing.
      </Text>

      <Text style={wowDesc}>
        It works for weather forecasts, unit conversions, historical facts, sports scores — anything
        you'd normally google. Just ask.
      </Text>
    </EmailLayout>
  );
}

const divider: React.CSSProperties = { borderColor: 'rgba(255,255,255,0.06)', margin: '28px 0' };
const wowHeadline: React.CSSProperties = { color: '#ffffff', fontSize: '26px', fontWeight: '700', letterSpacing: '-0.025em', margin: '0 0 20px' };
const wowDesc: React.CSSProperties = { color: '#94a3b8', fontSize: '15px', lineHeight: '1.7', margin: '0 0 16px' };
```

- [ ] **Step 4: Create `email-04-vocabulary.tsx`**

```tsx
import { Text, Heading, Hr } from '@react-email/components';
import * as React from 'react';
import { EmailLayout } from '../components/EmailLayout';
import { TipCard } from '../components/TipCard';
import { VideoPlaceholder } from '../components/VideoPlaceholder';
import type { EmailData } from '../render';

export default function Email04Vocabulary({ unsubscribeUrl }: EmailData) {
  return (
    <EmailLayout
      previewText="Teach Whisper Desk your words once — it remembers forever."
      unsubscribeUrl={unsubscribeUrl}
    >
      <TipCard
        hotkey="Correct"
        title="Fix a bad transcription in 15 seconds"
        description='Spot a mis-transcribed word? Highlight it and click "Correct." Whisper Desk learns your vocabulary permanently — that word will never be wrong again.'
      />

      <Hr style={divider} />

      <Heading style={wowHeadline}>Open, Navigate &amp; Search the Web by Voice</Heading>

      <VideoPlaceholder href="https://whisperdesk.net" />

      <Text style={wowDesc}>
        Say "open YouTube and search for lo-fi beats" or "go to gmail.com" and watch it happen.
        Full browser control by voice — no hands required.
      </Text>

      <Text style={wowDesc}>
        You can search Google, navigate to any URL, and open any website — all without touching the
        keyboard or mouse. It's the feature that makes people stop and say "wait, it can do that?"
      </Text>
    </EmailLayout>
  );
}

const divider: React.CSSProperties = { borderColor: 'rgba(255,255,255,0.06)', margin: '28px 0' };
const wowHeadline: React.CSSProperties = { color: '#ffffff', fontSize: '26px', fontWeight: '700', letterSpacing: '-0.025em', margin: '0 0 20px' };
const wowDesc: React.CSSProperties = { color: '#94a3b8', fontSize: '15px', lineHeight: '1.7', margin: '0 0 16px' };
```

- [ ] **Step 5: Commit**

```bash
git add landing-page/src/emails/sequences/
git commit -m "feat(email): add email templates 1-4 (welcome, clipboard, scratchpad, vocabulary)"
```

---

## Task 7: Create Email Sequence Templates (Emails 5–8)

**Files:**
- Create: `landing-page/src/emails/sequences/email-05-snippets.tsx`
- Create: `landing-page/src/emails/sequences/email-06-commands.tsx`
- Create: `landing-page/src/emails/sequences/email-07-obsidian.tsx`
- Create: `landing-page/src/emails/sequences/email-08-upgrade.tsx`

- [ ] **Step 1: Create `email-05-snippets.tsx`**

```tsx
import { Text, Heading, Hr } from '@react-email/components';
import * as React from 'react';
import { EmailLayout } from '../components/EmailLayout';
import { TipCard } from '../components/TipCard';
import { VideoPlaceholder } from '../components/VideoPlaceholder';
import type { EmailData } from '../render';

export default function Email05Snippets({ unsubscribeUrl }: EmailData) {
  return (
    <EmailLayout
      previewText="Snippets expand trigger words into full text blocks. Plus: travel time by voice."
      unsubscribeUrl={unsubscribeUrl}
    >
      <TipCard
        hotkey="Snippet"
        title="One word, an entire paragraph"
        description='Assign any short trigger word to a block of text. Say "command signature" and your full email signature appears instantly. Set it up once, use it forever.'
      />

      <Hr style={divider} />

      <Heading style={wowHeadline}>Navigation &amp; Travel Time by Voice</Heading>

      <VideoPlaceholder href="https://whisperdesk.net" />

      <Text style={wowDesc}>
        Ask "how long to drive to Pike Place Market?" and get a real-time travel estimate spoken
        back to you. No phone, no maps app, no switching context.
      </Text>

      <Text style={wowDesc}>
        Works for walking, driving, and transit — with live traffic factored in. It's one of those
        features you don't realize how much you needed until you've used it once.
      </Text>
    </EmailLayout>
  );
}

const divider: React.CSSProperties = { borderColor: 'rgba(255,255,255,0.06)', margin: '28px 0' };
const wowHeadline: React.CSSProperties = { color: '#ffffff', fontSize: '26px', fontWeight: '700', letterSpacing: '-0.025em', margin: '0 0 20px' };
const wowDesc: React.CSSProperties = { color: '#94a3b8', fontSize: '15px', lineHeight: '1.7', margin: '0 0 16px' };
```

- [ ] **Step 2: Create `email-06-commands.tsx`**

```tsx
import { Text, Heading, Hr } from '@react-email/components';
import * as React from 'react';
import { EmailLayout } from '../components/EmailLayout';
import { TipCard } from '../components/TipCard';
import { VideoPlaceholder } from '../components/VideoPlaceholder';
import type { EmailData } from '../render';

export default function Email06Commands({ unsubscribeUrl }: EmailData) {
  return (
    <EmailLayout
      previewText="47 built-in voice commands. Hands-free control of your whole PC."
      unsubscribeUrl={unsubscribeUrl}
    >
      <TipCard
        hotkey="command"
        title="Your voice now has a command prompt"
        description='Say "command" before any action: "command new tab", "command copy", "command open settings". The command prefix is the gateway to hands-free PC control.'
      />

      <Hr style={divider} />

      <Heading style={wowHeadline}>Built-in Voice Commands</Heading>

      <VideoPlaceholder href="https://whisperdesk.net" />

      <Text style={wowDesc}>
        Whisper Desk ships with 47 built-in commands covering the most common PC actions: open apps,
        control windows, switch tabs, paste clipboard entries, scroll pages, and more.
      </Text>

      <Text style={wowDesc}>
        You can use them right now without any setup. Say "command new tab" or "command scroll down"
        and see what happens. Everything is hands-free.
      </Text>
    </EmailLayout>
  );
}

const divider: React.CSSProperties = { borderColor: 'rgba(255,255,255,0.06)', margin: '28px 0' };
const wowHeadline: React.CSSProperties = { color: '#ffffff', fontSize: '26px', fontWeight: '700', letterSpacing: '-0.025em', margin: '0 0 20px' };
const wowDesc: React.CSSProperties = { color: '#94a3b8', fontSize: '15px', lineHeight: '1.7', margin: '0 0 16px' };
```

- [ ] **Step 3: Create `email-07-obsidian.tsx`**

```tsx
import { Text, Heading, Hr } from '@react-email/components';
import * as React from 'react';
import { EmailLayout } from '../components/EmailLayout';
import { TipCard } from '../components/TipCard';
import { VideoPlaceholder } from '../components/VideoPlaceholder';
import type { EmailData } from '../render';

export default function Email07Obsidian({ unsubscribeUrl }: EmailData) {
  return (
    <EmailLayout
      previewText="Multiple actions in one sentence. The most powerful feature you haven't tried."
      unsubscribeUrl={unsubscribeUrl}
    >
      <TipCard
        hotkey="Obsidian"
        title="Voice notes go straight to your vault"
        description="Connect Whisper Desk to your Obsidian vault and voice notes appear in the right folder automatically. Dictate, done. No copy-paste, no file management."
      />

      <Hr style={divider} />

      <Heading style={wowHeadline}>Voice Command Chaining</Heading>

      <VideoPlaceholder href="https://whisperdesk.net" />

      <Text style={wowDesc}>
        Say "command insert greeting and then open browser" and Whisper Desk executes both actions
        in sequence from a single voice input. Chain as many commands as you want with "and then".
      </Text>

      <Text style={wowDesc}>
        This is the feature power users build entire workflows around. Once you start chaining
        commands, single-action voice control feels slow.
      </Text>
    </EmailLayout>
  );
}

const divider: React.CSSProperties = { borderColor: 'rgba(255,255,255,0.06)', margin: '28px 0' };
const wowHeadline: React.CSSProperties = { color: '#ffffff', fontSize: '26px', fontWeight: '700', letterSpacing: '-0.025em', margin: '0 0 20px' };
const wowDesc: React.CSSProperties = { color: '#94a3b8', fontSize: '15px', lineHeight: '1.7', margin: '0 0 16px' };
```

- [ ] **Step 4: Create `email-08-upgrade.tsx`**

```tsx
import { Text, Heading, Hr, Link, Section } from '@react-email/components';
import * as React from 'react';
import { EmailLayout } from '../components/EmailLayout';
import { TipCard } from '../components/TipCard';
import { VideoPlaceholder } from '../components/VideoPlaceholder';
import type { EmailData } from '../render';

export default function Email08Upgrade({ unsubscribeUrl }: EmailData) {
  return (
    <EmailLayout
      previewText="Don't lose your vocabulary corrections, snippets, and commands."
      unsubscribeUrl={unsubscribeUrl}
    >
      <TipCard
        hotkey="F1 F2 F3"
        title="Your three power keys"
        description="F1 to dictate. F2 for clipboard history. F3 for scratch pad. Three keys — total voice control of your PC."
      />

      <Hr style={divider} />

      <Heading style={wowHeadline}>SMS Texting by Voice from Your PC</Heading>

      <VideoPlaceholder href="https://whisperdesk.net" />

      <Text style={wowDesc}>
        Dictate and send text messages without touching your phone. Whisper Desk connects to your
        phone and lets you compose and send SMS entirely by voice from your computer.
      </Text>

      <Hr style={divider} />

      {/* Upgrade CTA */}
      <Section style={ctaBox}>
        <Heading style={ctaHeadline}>⏰ Your trial ends in 6 days</Heading>
        <Text style={ctaDesc}>
          Everything you've set up — vocabulary corrections, snippets, voice commands — stays with
          the paid version. Don't start over.
        </Text>
        <Link href="https://whisperdesk.net/#pricing" style={ctaButton}>
          Keep My Setup — Upgrade Now
        </Link>
        <Text style={ctaNote}>
          Starting at $3.99/mo · Lifetime plans available · 30-day money-back guarantee
        </Text>
      </Section>
    </EmailLayout>
  );
}

const divider: React.CSSProperties = { borderColor: 'rgba(255,255,255,0.06)', margin: '28px 0' };
const wowHeadline: React.CSSProperties = { color: '#ffffff', fontSize: '26px', fontWeight: '700', letterSpacing: '-0.025em', margin: '0 0 20px' };
const wowDesc: React.CSSProperties = { color: '#94a3b8', fontSize: '15px', lineHeight: '1.7', margin: '0 0 16px' };

const ctaBox: React.CSSProperties = {
  backgroundColor: '#0f0f1a',
  border: '1px solid rgba(232,160,77,0.3)',
  borderRadius: '12px',
  padding: '28px 24px',
  textAlign: 'center',
  marginTop: '8px',
};

const ctaHeadline: React.CSSProperties = {
  color: '#ffffff',
  fontSize: '20px',
  fontWeight: '700',
  margin: '0 0 12px',
};

const ctaDesc: React.CSSProperties = {
  color: '#94a3b8',
  fontSize: '14px',
  lineHeight: '1.6',
  margin: '0 0 20px',
};

const ctaButton: React.CSSProperties = {
  display: 'inline-block',
  backgroundColor: '#e8a04d',
  borderRadius: '8px',
  color: '#000000',
  fontSize: '15px',
  fontWeight: '700',
  padding: '12px 28px',
  textDecoration: 'none',
};

const ctaNote: React.CSSProperties = {
  color: '#475569',
  fontSize: '12px',
  margin: '14px 0 0',
};
```

- [ ] **Step 5: Commit**

```bash
git add landing-page/src/emails/sequences/
git commit -m "feat(email): add email templates 5-8 (snippets, commands, obsidian, upgrade)"
```

---

## Task 8: Create lib/email.ts

**Files:**
- Create: `landing-page/src/lib/email.ts`

- [ ] **Step 1: Create `landing-page/src/lib/email.ts`**

```ts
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
 * Called by src/pages/api/webhooks/stripe.ts with this exact signature.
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
```

- [ ] **Step 2: Run build to verify lib/email.ts compiles cleanly**

```bash
cd landing-page && npm run build 2>&1 | grep -E "error|Error|warning" | head -20
```

Expected: no TypeScript errors related to lib/email.ts.

- [ ] **Step 3: Commit**

```bash
git add landing-page/src/lib/email.ts
git commit -m "feat(email): create lib/email.ts — sendLicenseEmail + sendSequenceEmail"
```

---

## Task 9: Create API Endpoints

**Files:**
- Create: `landing-page/src/pages/api/email/subscribe.ts`
- Create: `landing-page/src/pages/api/email/unsubscribe.ts`
- Create: `landing-page/src/pages/api/email/cron-send.ts`

- [ ] **Step 1: Create `subscribe.ts`**

```ts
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

    // Web: return 400 on invalid email. App: silently return 200 (spec requirement)
    if (!email || !isValidEmail(email)) {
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

    // Check existing row behaviour:
    //   - Fresh user: INSERT
    //   - Partial/completed/unsubscribed: INSERT OR IGNORE (do nothing)
    const token = crypto.randomUUID();

    await db.execute({
      sql: `INSERT OR IGNORE INTO email_sequence (email, source, unsubscribe_token)
            VALUES (?, ?, ?)`,
      args: [email, source, token],
    });

    // Also upsert into signups table for consistency (INSERT OR IGNORE — don't update existing)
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
```

- [ ] **Step 2: Create `unsubscribe.ts`**

```ts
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
```

- [ ] **Step 3: Create `cron-send.ts`**

```ts
import type { APIRoute } from 'astro';
import { db, dbAvailable, ensureEmailSequenceTable } from '../../../lib/db';
import { sendSequenceEmail } from '../../../lib/email';

// SEND_SCHEDULE[i] = minimum days_enrolled required before sending email (i+1)
// index = emails_sent value (number already sent, 0-indexed)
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
```

- [ ] **Step 4: Commit**

```bash
git add landing-page/src/pages/api/email/
git commit -m "feat(email): add subscribe, unsubscribe, cron-send API endpoints"
```

---

## Task 10: Full Build Verification

- [ ] **Step 1: Run full build**

```bash
cd landing-page && npm run build 2>&1
```

Expected output: build completes with no TypeScript errors and outputs `dist/` folder.

If there are errors, fix them before proceeding — do not move to download.astro changes until the build is clean.

- [ ] **Step 2: Commit any fixup changes**

```bash
git add -p  # stage only changed files
git commit -m "fix(email): resolve build errors from email template integration"
```

---

## Task 11: Modify download.astro (Web Email Capture)

**Files:**
- Modify: `landing-page/src/pages/download.astro`

The existing page has a 1200ms `setTimeout` redirect. We need to:
1. Add the email capture card above the spinner
2. Cancel the timer when the email input is focused
3. Trigger the redirect manually after submit or skip

- [ ] **Step 1: Add email capture form to `download.astro`**

Replace the entire `<body>` section (from `<body>` to `</body>`) with this. **Important:** the pixel-firing `<script>` block from the original is preserved verbatim inside `showDownloadAndRedirect()` — do not remove it. The auto-timer delay is reduced from 1200ms to 400ms to compensate for the 800ms delay inside `showDownloadAndRedirect` (total = 1200ms, same as original).

```html
<body>
  <div class="background-glow"></div>
  <div class="container">
    <!-- Email capture card — shown first, fades out on submit/skip -->
    <div id="email-card">
      <p class="card-label">Get tips during your trial</p>
      <h2 class="card-title">8 features most people miss</h2>
      <p class="card-desc">We'll send you a short email every few days showing off what Whisper Desk can really do.</p>
      <form id="email-form" onsubmit="return false">
        <input
          type="email"
          id="email-input"
          placeholder="your@email.com"
          autocomplete="email"
          class="email-input"
        />
        <button type="submit" id="notify-btn" class="btn-primary">Send me tips</button>
      </form>
      <button id="skip-btn" class="btn-skip">Skip →</button>
    </div>

    <!-- Download spinner — hidden until email step is done -->
    <div id="download-card" style="display:none">
      <div class="spinner-ring"></div>
      <h1>Secure Download Starting</h1>
      <p>
        If it doesn't start automatically, <a href="/api/download" id="manual-link">click here</a>.
      </p>
    </div>
  </div>

  <script define:vars={{ googleAdsId, googleAdsConversionLabel, metaPixelId, linkedinPartnerId, bingUetId, redditPixelId, twitterPixelId }}>
    // 400ms here + 800ms inside showDownloadAndRedirect = 1200ms total (same as original)
    let downloadTimer = setTimeout(startDownload, 400);

    const emailInput = document.getElementById('email-input');
    const emailForm = document.getElementById('email-form');
    const emailCard = document.getElementById('email-card');
    const downloadCard = document.getElementById('download-card');
    const skipBtn = document.getElementById('skip-btn');

    // Cancel auto-redirect when user focuses email field
    emailInput.addEventListener('focus', function() {
      clearTimeout(downloadTimer);
      downloadTimer = null;
    });

    // Skip: trigger download immediately
    skipBtn.addEventListener('click', function() {
      clearTimeout(downloadTimer);
      showDownloadAndRedirect();
    });

    // Submit: POST to subscribe, then redirect
    emailForm.addEventListener('submit', async function() {
      clearTimeout(downloadTimer);
      const email = emailInput.value.trim();
      if (email) {
        try {
          await fetch('/api/email/subscribe', {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({ email, source: 'web' }),
          });
        } catch (e) {
          // Silent failure — don't block download
        }
      }
      showDownloadAndRedirect();
    });

    function showDownloadAndRedirect() {
      emailCard.style.display = 'none';
      downloadCard.style.display = 'block';

      // ── Ad pixel firing (preserved from original download.astro) ──────────
      if (googleAdsId && googleAdsConversionLabel && typeof gtag !== 'undefined') {
        gtag('event', 'conversion', { send_to: googleAdsId + '/' + googleAdsConversionLabel });
      }
      if (metaPixelId && typeof fbq !== 'undefined') {
        fbq('track', 'Lead');
      }
      if (linkedinPartnerId && typeof window.lintrk !== 'undefined') {
        window.lintrk('track', { conversion_id: linkedinPartnerId });
      }
      if (bingUetId && typeof window.uetq !== 'undefined') {
        window.uetq = window.uetq || [];
        window.uetq.push('event', 'download', {});
      }
      // ── End pixel firing ──────────────────────────────────────────────────

      setTimeout(function() {
        window.location.href = '/api/download';
      }, 800);
    }

    function startDownload() {
      // Auto-fired only if user never focused the email input
      showDownloadAndRedirect();
    }
  </script>
</body>
```

Also add these styles inside the `<style>` block (before the closing `</style>`):

```css
    #email-card {
      text-align: center;
    }
    .card-label {
      color: #e8a04d;
      font-size: 11px;
      font-weight: 600;
      letter-spacing: 0.08em;
      text-transform: uppercase;
      margin: 0 0 8px;
    }
    .card-title {
      font-family: 'Outfit', sans-serif;
      font-size: 1.6rem;
      font-weight: 700;
      color: #ffffff;
      margin: 0 0 8px;
      letter-spacing: -0.025em;
    }
    .card-desc {
      color: #94a3b8;
      font-size: 0.9rem;
      margin: 0 0 20px;
      line-height: 1.5;
    }
    #email-form {
      display: flex;
      flex-direction: column;
      gap: 10px;
      margin-bottom: 12px;
    }
    .email-input {
      background: rgba(255,255,255,0.05);
      border: 1px solid rgba(255,255,255,0.15);
      border-radius: 8px;
      color: #e2e8f0;
      font-size: 0.9rem;
      padding: 10px 14px;
      outline: none;
      transition: border-color 0.2s;
      font-family: inherit;
    }
    .email-input:focus {
      border-color: rgba(232,160,77,0.5);
    }
    .btn-primary {
      background: #e8a04d;
      border: none;
      border-radius: 8px;
      color: #000;
      cursor: pointer;
      font-size: 0.9rem;
      font-weight: 700;
      padding: 10px 20px;
      transition: opacity 0.2s;
      font-family: inherit;
    }
    .btn-primary:hover { opacity: 0.85; }
    .btn-skip {
      background: none;
      border: none;
      color: #64748b;
      cursor: pointer;
      font-size: 0.85rem;
      padding: 4px 8px;
      font-family: inherit;
      transition: color 0.2s;
    }
    .btn-skip:hover { color: #94a3b8; }
```

- [ ] **Step 2: Run build to verify**

```bash
cd landing-page && npm run build 2>&1 | tail -10
```

Expected: build succeeds.

- [ ] **Step 3: Commit**

```bash
git add landing-page/src/pages/download.astro
git commit -m "feat(email): add optional email capture to download page"
```

---

## Task 12: Add Email Step to Desktop First-Run Wizard

**Files:**
- Modify: `ui/first_run_setup.py`

The wizard has a `QStackedWidget` (`self.stack`) with pages added via `self.stack.addWidget(...)`. Page 0 = model selection, page 1 = voice intelligence. We add page 2 = optional email capture.

- [ ] **Step 1: Add module-level imports to `first_run_setup.py`**

Find the existing `from PyQt6.QtWidgets import (...)` block at the top of `ui/first_run_setup.py` and add `QLineEdit` to it. Also add these stdlib imports to the top-level import block:

```python
import threading
import urllib.request
import json as _json
```

`QLineEdit` is required by `_build_email_page` and is not in the existing QtWidgets import list.

- [ ] **Step 2: Add `_build_email_page` method to `FirstRunSetupDialog`**

Find the method `_build_voice_intelligence_page` in `ui/first_run_setup.py` and add a new method after it:

```python
def _build_email_page(self) -> QWidget:
    """Build the optional email tip subscription page (last step)."""

    page = QWidget()
    layout = QVBoxLayout(page)
    layout.setContentsMargins(40, 40, 40, 40)
    layout.setSpacing(0)

    # Heading
    title = QLabel("Want tips while you explore?")
    title.setStyleSheet("""
        QLabel {
            color: #ffffff;
            font-size: 22px;
            font-weight: 700;
            margin-bottom: 10px;
        }
    """)
    title.setWordWrap(True)
    layout.addWidget(title)

    # Description
    desc = QLabel(
        "We'll send you 8 short emails showing off features most people miss. "
        "One every few days — no spam, unsubscribe any time."
    )
    desc.setStyleSheet("color: #94a3b8; font-size: 13px; line-height: 1.6; margin-bottom: 24px;")
    desc.setWordWrap(True)
    layout.addWidget(desc)

    layout.addSpacing(20)

    # Email input
    self.email_input = QLineEdit()
    self.email_input.setPlaceholderText("your@email.com")
    self.email_input.setStyleSheet("""
        QLineEdit {
            background: rgba(255, 255, 255, 0.05);
            border: 1px solid rgba(255, 255, 255, 0.15);
            border-radius: 8px;
            color: #e2e8f0;
            font-size: 14px;
            padding: 10px 14px;
        }
        QLineEdit:focus {
            border-color: rgba(232, 160, 77, 0.5);
        }
    """)
    layout.addWidget(self.email_input)

    layout.addSpacing(12)

    # Submit button
    submit_btn = QPushButton("Send me tips")
    submit_btn.setStyleSheet("""
        QPushButton {
            background: #e8a04d;
            border: none;
            border-radius: 8px;
            color: #000000;
            font-size: 14px;
            font-weight: 700;
            padding: 10px 20px;
        }
        QPushButton:hover { background: #d4903d; }
    """)
    submit_btn.setCursor(Qt.CursorShape.PointingHandCursor)

    def _on_submit():
        email = self.email_input.text().strip()
        # Fire-and-forget in a daemon thread — MUST NOT block the Qt main thread
        if email:
            def _post():
                try:
                    data = _json.dumps({"email": email, "source": "app"}).encode()
                    req = urllib.request.Request(
                        "https://whisperdesk.net/api/email/subscribe",
                        data=data,
                        headers={"Content-Type": "application/json"},
                        method="POST",
                    )
                    urllib.request.urlopen(req, timeout=3)
                except Exception:
                    pass  # Silent failure — never blocks UI
            import threading
            threading.Thread(target=_post, daemon=True).start()
        self.accept()  # Close dialog immediately, regardless of network (positive close)

    submit_btn.clicked.connect(_on_submit)
    layout.addWidget(submit_btn)

    layout.addSpacing(8)

    # Skip link
    skip_link = QPushButton("Skip")
    skip_link.setStyleSheet("""
        QPushButton {
            background: none;
            border: none;
            color: #64748b;
            font-size: 13px;
            padding: 4px;
        }
        QPushButton:hover { color: #94a3b8; }
    """)
    skip_link.setCursor(Qt.CursorShape.PointingHandCursor)
    # Use accept() (not _on_skip) — user completed setup, this is a positive close
    skip_link.clicked.connect(self.accept)
    layout.addWidget(skip_link)

    layout.addStretch()
    return page
```

- [ ] **Step 2: Register the new page in `_setup_ui`**

Find this line in `_setup_ui`:
```python
        self.stack.addWidget(self._build_voice_intelligence_page())
```

Add the email page after it:
```python
        self.stack.addWidget(self._build_voice_intelligence_page())
        self.stack.addWidget(self._build_email_page())
```

- [ ] **Step 3: Replace `_on_tts_finish` to advance to email page instead of closing**

The existing `_on_tts_finish` (line 651) saves the TTS preference and calls `self.accept()` to close the dialog. Replace only the `self.accept()` call with `self.stack.setCurrentIndex(2)` to advance to the email page instead. The full replacement body is:

```python
    def _on_tts_finish(self):
        """Save TTS preference and advance to the optional email tips page."""
        if self.tts_off_radio.isChecked():
            try:
                from config import get_state
                state = get_state()
                state.set("voice_intelligence.tts_enabled", False)
            except Exception as e:
                print(f"Failed to save TTS preference: {e}")
        # Advance to email tips page (page index 2) instead of closing
        self.stack.setCurrentIndex(2)
```

- [ ] **Step 4: Verify the app starts without errors**

```bash
python diagnostics.py 2>&1 | tail -10
```

Expected: no import errors. The dialog is not shown by diagnostics, so this only validates imports.

- [ ] **Step 5: Commit**

```bash
git add ui/first_run_setup.py
git commit -m "feat(email): add optional email step to first-run setup wizard"
```

---

## Task 13: GCP Cloud Scheduler Setup (Manual)

This task cannot be automated — it requires GCP console access. Complete after deploying the updated Cloud Run service.

- [ ] **Step 1: Add secrets to GCP Secret Manager**

In the GCP console (`console.cloud.google.com`) → Secret Manager → project `intent-flow-6a0a8`:

Create two new secrets:
- `RESEND_API_KEY` — value: your Resend API key from [resend.com/api-keys](https://resend.com/api-keys)
- `CRON_SECRET` — value: any random UUID (generate with `python -c "import uuid; print(uuid.uuid4())"`)

- [ ] **Step 2: Add secrets to Cloud Run service**

GCP Console → Cloud Run → `landing-page` service → Edit & Deploy New Revision → Variables & Secrets tab → add both secrets as env vars.

- [ ] **Step 3: Verify the sending domain in Resend**

In [resend.com/domains](https://resend.com/domains), add and verify `whisperdesk.net` as a sending domain. Add the required DNS records to your domain registrar. Emails will send from `tips@whisperdesk.net`.

- [ ] **Step 4: Create Cloud Scheduler job**

GCP Console → Cloud Scheduler → Create Job:
- **Name:** `email-sequence-cron`
- **Region:** `us-central1`
- **Schedule:** `0 9 * * *` (9am UTC daily)
- **Timezone:** UTC
- **Target:** HTTP
- **URL:** `https://whisperdesk.net/api/email/cron-send`
- **HTTP method:** POST
- **Body:** `{}`
- **Headers:** Add header `X-Cron-Secret: <your CRON_SECRET value>`
- **Auth header:** None (we use our own secret header)
- **Retry config:** Max retries: 3

- [ ] **Step 5: Test the cron endpoint manually**

```bash
curl -X POST https://whisperdesk.net/api/email/cron-send \
  -H "X-Cron-Secret: YOUR_CRON_SECRET" \
  -H "Content-Type: application/json" \
  -d "{}"
```

Expected response: `{"sent":0,"skipped":0,"errors":0}` (no subscribers yet — that's fine).

---

## Task 14: Final Integration Verification

- [ ] **Step 1: Run full build one last time**

```bash
cd landing-page && npm run build 2>&1
```

Expected: clean build, no errors.

- [ ] **Step 2: Test subscribe endpoint locally**

```bash
cd landing-page && npm run dev &
sleep 3
curl -X POST http://localhost:3000/api/email/subscribe \
  -H "Content-Type: application/json" \
  -d '{"email":"test@example.com","source":"web"}'
```

Expected: `{"ok":true}`

- [ ] **Step 3: Test unsubscribe endpoint locally**

```bash
curl "http://localhost:3000/api/email/unsubscribe?token=nonexistent"
```

Expected: HTML page with "You've been unsubscribed" message, HTTP 200.

- [ ] **Step 4: Test cron endpoint returns 401 without secret**

```bash
curl -X POST http://localhost:3000/api/email/cron-send \
  -H "Content-Type: application/json"
```

Expected: HTTP 401 Unauthorized.

- [ ] **Step 5: Final commit & push**

```bash
git add -A
git status  # review any unstaged changes
git commit -m "feat(email): email onboarding sequence — final integration" --allow-empty-if-no-changes 2>/dev/null || true
git push origin claude/jolly-keller
```
