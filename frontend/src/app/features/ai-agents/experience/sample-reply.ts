import type { ExperienceSettings } from './experience-settings';

// Examples are chat content selected by the agent language, independently of the editor locale.
const samples = {
  en: {
    professional: 'Thank you for the details.',
    friendly: 'Happy to help!',
    concise: 'Understood.',
    question: 'Which day would you prefer?',
    detail: 'You can also suggest a time that works for you.',
  },
  ar: {
    professional: 'شكرًا على هذه التفاصيل.',
    friendly: 'أهلًا بك، يسعدني مساعدتك!',
    concise: 'حسنًا.',
    question: 'أيّ يوم يناسبك؟',
    detail: 'يمكنك أيضًا اقتراح الوقت الذي تفضّله.',
  },
  syrian: {
    professional: 'شكرًا على هالتفاصيل.',
    friendly: 'أهلًا وسهلًا، من عيوني!',
    concise: 'تمام.',
    question: 'أي يوم بناسبك؟',
    detail: 'وفيك كمان تخبرني شو الوقت الأنسب إلك.',
  },
};

export function sampleReply(settings: ExperienceSettings, question: string): string {
  const matchArabic = /\p{Script=Arabic}/u.test(question);
  const legacy = settings.mode === 'instant';
  const arabic = legacy || settings.language === 'auto' ? matchArabic : settings.language === 'ar';
  const words = !arabic
    ? samples.en
    : !legacy && settings.dialect === 'syrian'
      ? samples.syrian
      : samples.ar;
  if (legacy) return words.question;
  const intro = settings.length === 'short' ? '' : words[settings.tone] + '\n\n';
  const detail = settings.length === 'detailed' ? ' ' + words.detail : '';
  return intro + words.question + detail + (settings.emoji === 'light' ? ' 🙂' : '');
}

const pause = /^(?:لحظة|دقيقة|نسيت قلك|one moment|hold on|one second|just a moment)$/iu;
const punctuation = /^(?:\.{1,3}|…|\?{1,2}|؟{1,2}|!{1,2})$/u;
const greeting = /^(?:hi|hello|hey|مرحبا|مرحبًا|مرحباً|أهلا|هلا|السلام عليكم)$/iu;

// Use the latest uninterrupted question as WebPacing.Listen does. A pause at the
// end of a burst should silence an already scheduled sample even after a question.
export function sampleQuestion(burst: readonly string[]): string {
  const last = burst.at(-1);
  if (!last || pause.test(last)) return '';
  let first = 0;
  while (
    first < burst.length - 1 &&
    [pause, punctuation, greeting].some((test) => test.test(burst[first]))
  )
    first++;
  const question = burst.slice(first).join(' ');
  return punctuation.test(question) ? '' : question;
}

// Mirror the length and elapsed-time bounds in WebPacing.Window without network or model time.
export function sampleDelay(
  settings: ExperienceSettings,
  question: string,
  answer: string,
  elapsed: number,
): number | null {
  if (settings.mode === 'instant') return 0;
  if (!question) return null;
  if (/عاجل|طارئ|شكوى|مستعجل|urgent|emergency|complaint/iu.test(question)) return 0;
  const target = 1200 + Math.min(800, question.length * 12) + Math.min(1500, answer.length * 9);
  return Math.min(
    Math.max(0, settings.maxGroupMs - elapsed),
    settings.maxAddedMs,
    Math.max(settings.listeningMs, target),
  );
}
