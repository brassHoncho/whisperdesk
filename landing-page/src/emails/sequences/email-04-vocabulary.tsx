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
