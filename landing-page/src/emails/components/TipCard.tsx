import { Section, Text } from '@react-email/components';
import * as React from 'react';

interface TipCardProps {
  hotkey: string;
  title: string;
  description: string;
}

export function TipCard({ hotkey, title, description }: TipCardProps) {
  return (
    <Section style={card}>
      <Section style={cardInner}>
        <Text style={label}>Quick Tip</Text>
        <Section style={row}>
          <Text style={badge}>{hotkey}</Text>
          <Text style={titleStyle}>{title}</Text>
        </Section>
        <Text style={desc}>{description}</Text>
      </Section>
    </Section>
  );
}

const card: React.CSSProperties = {
  backgroundColor: '#0f0f1a',
  border: '1px solid rgba(255,255,255,0.08)',
  borderLeft: '3px solid #e8a04d',
  borderRadius: '8px',
  marginBottom: '28px',
};

const cardInner: React.CSSProperties = {
  padding: '16px 20px',
};

const label: React.CSSProperties = {
  color: '#e8a04d',
  fontSize: '11px',
  fontWeight: '600',
  letterSpacing: '0.08em',
  textTransform: 'uppercase',
  margin: '0 0 10px',
};

// Note: no flexbox — Outlook (2016/2019/365) does not render CSS flex.
// Use inline-block + vertical-align for the badge+title row instead.
const row: React.CSSProperties = {
  marginBottom: '8px',
};

const badge: React.CSSProperties = {
  display: 'inline-block',
  verticalAlign: 'middle',
  backgroundColor: 'rgba(232,160,77,0.15)',
  border: '1px solid rgba(232,160,77,0.3)',
  borderRadius: '6px',
  color: '#e8a04d',
  fontSize: '13px',
  fontWeight: '700',
  fontFamily: 'monospace',
  padding: '2px 8px',
  marginRight: '10px',
};

const titleStyle: React.CSSProperties = {
  display: 'inline-block',
  verticalAlign: 'middle',
  color: '#ffffff',
  fontSize: '15px',
  fontWeight: '600',
  margin: 0,
};

const desc: React.CSSProperties = {
  color: '#94a3b8',
  fontSize: '14px',
  lineHeight: '1.6',
  margin: 0,
};
