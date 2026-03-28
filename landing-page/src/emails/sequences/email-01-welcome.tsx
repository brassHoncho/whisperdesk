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
