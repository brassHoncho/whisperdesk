export interface EmailMeta {
  subject: string;
  previewText: string;
}

// 0-indexed. subjects[0] = Email 1 (day 0), subjects[7] = Email 8 (day 24)
export const SUBJECTS: EmailMeta[] = [
  {
    subject: "You're in — here's how to start talking to your PC",
    previewText: "Press F1, speak, done. Plus: ask your PC anything.",
  },
  {
    subject: "Never lose a dictation again (press F2)",
    previewText: "Every transcription saved automatically. Plus: set reminders by voice.",
  },
  {
    subject: "Your floating notepad (F3) + weather by voice",
    previewText: "A notepad that follows you everywhere. Plus: ask about the weather.",
  },
  {
    subject: "Fix a bad transcription in 15 seconds",
    previewText: "Teach Whisper Desk your words once — it remembers forever.",
  },
  {
    subject: "Say one word, type a whole paragraph",
    previewText: "Snippets expand trigger words into full text blocks. Plus: travel time by voice.",
  },
  {
    subject: "Your voice now has a command prompt",
    previewText: "47 built-in voice commands. Hands-free control of your whole PC.",
  },
  {
    subject: "Chain voice commands like a pro",
    previewText: "Multiple actions in one sentence. The most powerful feature you haven't tried.",
  },
  {
    subject: "6 days left — here's what you'd be keeping",
    previewText: "Don't lose your vocabulary corrections, snippets, and commands.",
  },
];
