import { Text, Heading, Hr } from '@react-email/components';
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
