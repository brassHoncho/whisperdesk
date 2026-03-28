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
