import {
  Html,
  Head,
  Body,
  Container,
  Section,
  Text,
  Link,
  Preview,
  Font,
} from '@react-email/components';
import * as React from 'react';

interface EmailLayoutProps {
  previewText: string;
  unsubscribeUrl: string;
  children: React.ReactNode;
}

export function EmailLayout({ previewText, unsubscribeUrl, children }: EmailLayoutProps) {
  return (
    <Html lang="en">
      <Head>
        <Font
          fontFamily="system-ui"
          fallbackFontFamily={['Arial', 'sans-serif']}
          webFont={undefined}
          fontWeight={400}
          fontStyle="normal"
        />
      </Head>
      <Preview>{previewText}</Preview>
      <Body style={body}>
        {/* Amber accent top bar */}
        <Section style={accentBar} />

        <Container style={container}>
          {/* Logo header */}
          <Section style={header}>
            <Text style={logoText}>Whisper Desk</Text>
          </Section>

          {/* Email body content */}
          {children}

          {/* Footer */}
          <Section style={footer}>
            <Text style={footerText}>
              You're receiving this because you downloaded Whisper Desk.{' '}
              <Link href={unsubscribeUrl} style={unsubLink}>
                Unsubscribe from these tips
              </Link>
            </Text>
          </Section>
        </Container>
      </Body>
    </Html>
  );
}

const body: React.CSSProperties = {
  backgroundColor: '#030712',
  fontFamily: 'system-ui, -apple-system, Arial, sans-serif',
  margin: 0,
  padding: 0,
};

const accentBar: React.CSSProperties = {
  backgroundColor: '#e8a04d',
  height: '4px',
  width: '100%',
};

const container: React.CSSProperties = {
  maxWidth: '600px',
  margin: '0 auto',
  padding: '0 24px 40px',
};

const header: React.CSSProperties = {
  padding: '24px 0 20px',
  borderBottom: '1px solid rgba(255,255,255,0.06)',
  marginBottom: '32px',
};

const logoText: React.CSSProperties = {
  color: '#ffffff',
  fontSize: '20px',
  fontWeight: '700',
  margin: 0,
  letterSpacing: '-0.025em',
};

const footer: React.CSSProperties = {
  marginTop: '40px',
  paddingTop: '24px',
  borderTop: '1px solid rgba(255,255,255,0.06)',
};

const footerText: React.CSSProperties = {
  color: '#475569',
  fontSize: '12px',
  lineHeight: '1.5',
  margin: 0,
};

const unsubLink: React.CSSProperties = {
  color: '#475569',
  textDecoration: 'underline',
};
