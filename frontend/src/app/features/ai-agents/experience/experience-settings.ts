export type PacingMode = 'instant' | 'natural' | 'detailed' | 'custom' | 'compare';

export interface ExperienceSettings {
  readonly mode: PacingMode;
  readonly listeningMs: number;
  readonly maxGroupMs: number;
  readonly maxAddedMs: number;
  readonly typingIndicator: boolean;
  readonly splitReplies: boolean;
  readonly bubbleGapMs: number;
  readonly tone: 'professional' | 'friendly' | 'concise';
  readonly language: 'auto' | 'ar' | 'en';
  readonly dialect: 'standard' | 'syrian';
  readonly length: 'auto' | 'short' | 'detailed';
  readonly emoji: 'none' | 'light';
}

export interface ExperienceMetric {
  readonly mode: string;
  readonly messages: number;
  readonly replies: number;
  readonly grouped: number;
  readonly interrupted: number;
  readonly handoffs: number;
  readonly meanReplyMs: number | null;
  readonly rated: number;
  readonly helpful: number;
  readonly conversations: number;
}

export interface AgentExperienceRead {
  readonly settings: ExperienceSettings;
  readonly metrics: readonly ExperienceMetric[];
  readonly configured?: boolean;
}

export type TimeKey = 'listeningMs' | 'maxGroupMs' | 'maxAddedMs' | 'bubbleGapMs';

export const modeNames = {
  instant: $localize`:@@experience.instant:Instant`,
  natural: $localize`:@@experience.natural:Natural`,
  detailed: $localize`:@@experience.detailed:Detailed`,
  custom: $localize`:@@experience.custom:Custom`,
  compare: $localize`:@@experience.compare:Compare on the website`,
  paced: $localize`:@@experience.paced:Timing only`,
} as const;

export const styleFields = [
  {
    key: 'tone',
    title: $localize`:@@experience.tone:Tone`,
    choices: [
      ['professional', $localize`:@@experience.professional:Professional`],
      ['friendly', $localize`:@@experience.friendly:Friendly`],
      ['concise', $localize`:@@experience.concise:Direct`],
    ],
  },
  {
    key: 'length',
    title: $localize`:@@experience.length:Reply length`,
    choices: [
      ['auto', $localize`:@@experience.autoLength:Adapt to the question`],
      ['short', $localize`:@@experience.short:Short`],
      ['detailed', $localize`:@@preference.detailed:Detailed`],
    ],
  },
  {
    key: 'language',
    title: $localize`:@@experience.language:Reply language`,
    choices: [
      ['auto', $localize`:@@experience.autoLanguage:Match the visitor`],
      ['en', $localize`:@@experience.english:English`],
      ['ar', $localize`:@@experience.arabic:Arabic`],
    ],
  },
  {
    key: 'dialect',
    title: $localize`:@@experience.dialect:Arabic variety`,
    choices: [
      ['standard', $localize`:@@experience.standard:Standard Arabic`],
      ['syrian', $localize`:@@experience.syrian:Syrian Arabic`],
    ],
  },
  {
    key: 'emoji',
    title: $localize`:@@experience.emoji:Emoji`,
    choices: [
      ['none', $localize`:@@experience.none:None`],
      ['light', $localize`:@@experience.light:Occasional`],
    ],
  },
] as const;

export const timeBounds = {
  listeningMs: [400, 2500],
  maxGroupMs: [800, 6000],
  maxAddedMs: [0, 4000],
  bubbleGapMs: [0, 1500],
} as const;

export const timingFields = [
  {
    key: 'listeningMs',
    title: $localize`:@@experience.listening:Pause after each message`,
  },
  {
    key: 'maxGroupMs',
    title: $localize`:@@experience.maxGroup:Maximum time to group messages`,
  },
  {
    key: 'maxAddedMs',
    title: $localize`:@@experience.maxAdded:Maximum added delay`,
  },
] as const;

export function timeValid(s: ExperienceSettings, key: TimeKey): boolean {
  const ms = s[key];
  const [min, max] = timeBounds[key];
  return Number.isInteger(ms) && ms >= min && ms <= max;
}

export function validSettings(s: ExperienceSettings): boolean {
  return (
    timingFields.every(({ key }) => timeValid(s, key)) &&
    timeValid(s, 'bubbleGapMs') &&
    s.maxGroupMs >= s.listeningMs
  );
}

export function withMode(settings: ExperienceSettings, mode: PacingMode): ExperienceSettings {
  if (mode === 'custom') return { ...settings, mode };
  const detailed = mode === 'detailed';
  return {
    ...settings,
    mode,
    listeningMs: detailed ? 1500 : 1200,
    maxGroupMs: detailed ? 4000 : 3000,
    maxAddedMs: detailed ? 3000 : 2500,
  };
}
