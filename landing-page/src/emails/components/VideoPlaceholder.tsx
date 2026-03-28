import { Section, Link, Text } from '@react-email/components';
import * as React from 'react';

interface VideoPlaceholderProps {
  // TODO: replace with real YouTube URL when video is recorded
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
          {/* Note: no flexbox — using padding + text-align for centering, Outlook-safe */}
          <Section style={playCircle}>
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
  paddingLeft: '4px',
  textAlign: 'center',
  lineHeight: '64px',
};

const captionStyle: React.CSSProperties = {
  color: '#64748b',
  fontSize: '13px',
  textAlign: 'center',
  marginTop: '8px',
};
