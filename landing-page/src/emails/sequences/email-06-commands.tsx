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
