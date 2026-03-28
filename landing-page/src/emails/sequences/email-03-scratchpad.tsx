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
