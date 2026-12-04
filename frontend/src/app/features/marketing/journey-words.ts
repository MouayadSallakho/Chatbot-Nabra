import { words } from './studio-words';
const suggestions: Readonly<Record<string, readonly [string, string]>> = {
  'back-in-stock': [
    'Your requested size is back. Would you like the product details?',
    'عاد المقاس الذي طلبته إلى المخزون. هل تود الاطلاع على تفاصيل المنتج؟',
  ],
  'abandoned-cart': ['Do you need help completing your order?', 'هل تحتاج إلى مساعدة لإكمال طلبك؟'],
  'welcome-offer': [
    'Thank you for subscribing. Would you like to see your welcome offer?',
    'شكراً لاشتراكك. هل تود الاطلاع على عرض الترحيب؟',
  ],
  'seasonal-launch': [
    'The collection you asked about is available. Would you like the details?',
    'أصبحت المجموعة التي أبديت اهتمامك بها متاحة. هل تود معرفة التفاصيل؟',
  ],
  replenishment: [
    'Would you like to reorder the item you previously purchased?',
    'هل ترغب في إعادة طلب المنتج الذي اشتريته سابقاً؟',
  ],
  'win-back': [
    'Would you like to hear what is new in the collection you follow?',
    'هل تود معرفة جديد المجموعة التي تتابعها؟',
  ],
  'booking-waitlist': [
    'A place has opened for the booking you requested. Would you like to confirm availability?',
    'أصبح هناك شاغر للموعد الذي طلبته. هل تود التحقق من توفره؟',
  ],
  'travel-quote': [
    'Do you have any questions about the travel quote you requested?',
    'هل لديك أسئلة عن العرض السياحي الذي طلبته؟',
  ],
  'booking-reminder': [
    'This is a reminder about your confirmed booking. Contact us if your plans change.',
    'نذكّرك بموعد حجزك المؤكد. تواصل معنا إذا تغيّرت خططك.',
  ],
  'instagram-comment': [
    'Thanks for your question on our post. What would you like to know about this item?',
    'شكراً لسؤالك على منشورنا. ماذا تود أن تعرف عن هذا المنتج؟',
  ],
  'messenger-ad': [
    'Thanks for your enquiry. Would you like to speak with a consultant?',
    'شكراً لاستفسارك. هل ترغب في التواصل مع أحد المستشارين؟',
  ],
  'support-feedback': [
    'How was your experience with the support request we recently closed?',
    'كيف كانت تجربتك مع طلب الدعم الذي أغلقناه مؤخراً؟',
  ],
};
export function messageSuggestion(journey: string, language: string) {
  return suggestions[journey]?.[language === 'ar' ? 1 : 0] ?? '';
}
export function localInput(value: string | null | undefined) {
  if (!value) return '';
  const d = new Date(value);
  return Number.isNaN(d.valueOf())
    ? ''
    : new Date(d.valueOf() - d.getTimezoneOffset() * 60_000).toISOString().slice(0, 16);
}
export function channelLabel(code: string) {
  return code === 'instagram'
    ? words.instagram
    : code === 'messenger'
      ? words.messenger
      : code === 'whatsapp'
        ? words.whatsapp
        : code;
}
