import { renderAsync } from '@react-email/components';
import * as React from 'react';

export interface EmailData {
  unsubscribeUrl: string;
}

/**
 * Render email template N (1-indexed: 1–8) to an HTML string.
 */
export async function renderEmail(n: number, data: EmailData): Promise<string> {
  // Dynamic import keeps each template out of the main bundle
  const modules: Record<number, () => Promise<{ default: React.ComponentType<EmailData> }>> = {
    1: () => import('./sequences/email-01-welcome'),
    2: () => import('./sequences/email-02-clipboard'),
    3: () => import('./sequences/email-03-scratchpad'),
    4: () => import('./sequences/email-04-vocabulary'),
    5: () => import('./sequences/email-05-snippets'),
    6: () => import('./sequences/email-06-commands'),
    7: () => import('./sequences/email-07-obsidian'),
    8: () => import('./sequences/email-08-upgrade'),
  };

  const loader = modules[n];
  if (!loader) throw new Error(`Unknown email number: ${n}`);

  const { default: Template } = await loader();
  return renderAsync(React.createElement(Template, data));
}
