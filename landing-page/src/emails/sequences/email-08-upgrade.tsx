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
