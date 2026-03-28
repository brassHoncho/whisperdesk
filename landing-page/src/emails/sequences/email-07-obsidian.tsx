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
