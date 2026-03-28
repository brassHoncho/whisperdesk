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
 * as LICENSE_PRIVATE_KEY — base64-encoded PEM (PKCS8 format).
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
