// @ts-expect-error No Node type declarations are installed in this workspace.
import { readFileSync } from 'node:fs';
import { LANGUAGE_STORAGE_KEY } from '@app/core/i18n/language';
import {
  THEME_ATTRIBUTE,
  THEME_PREFERENCES,
  THEME_STORAGE_KEY,
  TRANSPARENCY_ATTRIBUTE,
  TRANSPARENCY_STORAGE_KEY,
} from './theme';

/**
 * Guards the one duplication in the theming and language design.
 *
 * The pre-bootstrap script in `src/index.html` has to read the stored theme and
 * language and stamp `data-theme`, `lang` and `dir` before the bundle exists --
 * that is the entire point of it, and why a dark-mode reader does not see a
 * white flash and an Arabic reader does not see the layout jump on every load.
 * It therefore hard-codes the same storage keys, attribute and values that
 * theme.ts and language.ts export, and it cannot import them.
 *
 * So this spec reads the real index.html (from the working directory, which is
 * frontend/, as for the widget loader's spec) and RUNS its inline script against
 * fake browsers, one per case. A changed constant, a broken branch or a second
 * inline script fails here, by name.
 */
const INDEX_HTML: string = readFileSync('src/index.html', 'utf8');
const FONTS_SCSS: string = readFileSync('src/styles/_fonts.scss', 'utf8');

const INLINE_SCRIPTS = [
  ...INDEX_HTML.matchAll(/<script(?![^>]*\bsrc=)[^>]*>([\s\S]*?)<\/script>/g),
].map((match) => match[1]);

interface FakeBrowser {
  readonly path?: string;
  readonly search?: string;
  readonly stored?: Readonly<Record<string, string>>;
  readonly storageThrows?: boolean;
  readonly languages?: readonly string[];
  readonly prefersDark?: boolean;
}

/** What the script appended to <head>: one entry per preload link. */
interface FakeLink {
  fetchPriority?: string;
  rel?: string;
  as?: string;
  type?: string;
  crossOrigin?: string;
  href?: string;
}

/** Runs the inline script in a fake browser and returns what it wrote on <html>. */
function startPage(browser: FakeBrowser = {}): Record<string, string> {
  return boot(browser).attributes;
}

/** The same, with the preload links it added to <head>. */
function boot(browser: FakeBrowser = {}): {
  attributes: Record<string, string>;
  preloads: FakeLink[];
} {
  const attributes: Record<string, string> = {};
  const preloads: FakeLink[] = [];
  const root = {
    setAttribute: (name: string, value: string) => {
      attributes[name] = value;
    },
  };
  const storage = {
    getItem: (key: string) => {
      if (browser.storageThrows) {
        throw new Error('SecurityError');
      }

      return browser.stored?.[key] ?? null;
    },
  };
  const languages = browser.languages ?? ['en-US', 'en'];

  // Test-only: executing the page's own startup code is exactly what is under test.
  const run = new Function(
    'document',
    'localStorage',
    'window',
    'location',
    'navigator',
    INLINE_SCRIPTS[0],
  );
  run(
    {
      documentElement: root,
      createElement: (): FakeLink => ({}),
      head: { appendChild: (link: FakeLink) => preloads.push(link) },
    },
    storage,
    { matchMedia: () => ({ matches: browser.prefersDark ?? false }) },
    { pathname: browser.path ?? '/overview', search: browser.search ?? '' },
    { languages, language: languages[0] },
  );

  return { attributes, preloads };
}

const GEIST = '/fonts/geist/geist-latin.v1.woff2';
const ARABIC_400 = '/fonts/ibm-plex-sans-arabic/ibm-plex-sans-arabic-arabic-400.v1.woff2';
const hrefs = (browser: FakeBrowser): string[] =>
  boot(browser).preloads.map((link) => link.href ?? '');

describe('startup contract with src/index.html', () => {
  it('has exactly one inline script: the edge allows inline code by hash, one hash per script', () => {
    expect(INLINE_SCRIPTS.length).toBe(1);
  });

  it('reads the storage keys that theme.ts and language.ts own', () => {
    expect(THEME_STORAGE_KEY).toBe('omniai.theme');
    expect(LANGUAGE_STORAGE_KEY).toBe('omniai.lang');
    expect(INLINE_SCRIPTS[0]).toContain(`'${THEME_STORAGE_KEY}'`);
    expect(INLINE_SCRIPTS[0]).toContain(`'${LANGUAGE_STORAGE_KEY}'`);
    expect(INLINE_SCRIPTS[0]).toContain(`'${THEME_ATTRIBUTE}'`);
    expect(TRANSPARENCY_STORAGE_KEY).toBe('omniai.transparency');
    expect(INLINE_SCRIPTS[0]).toContain(`'${TRANSPARENCY_STORAGE_KEY}'`);
    expect(INLINE_SCRIPTS[0]).toContain(`'${TRANSPARENCY_ATTRIBUTE}'`);
    // index.html tests for 'dark' and 'system' by name, and treats a missing
    // value as 'system'.
    expect(THEME_PREFERENCES).toEqual(['system', 'light', 'dark']);
  });

  describe('theme', () => {
    it('applies a stored dark choice', () => {
      expect(startPage({ stored: { [THEME_STORAGE_KEY]: 'dark' } })[THEME_ATTRIBUTE]).toBe('dark');
    });

    it('follows the system when nothing is stored', () => {
      expect(startPage({ prefersDark: true })[THEME_ATTRIBUTE]).toBe('dark');
      expect(startPage({ prefersDark: false })[THEME_ATTRIBUTE]).toBe('light');
    });

    it('lets a stored light choice win over a dark system', () => {
      expect(
        startPage({ stored: { [THEME_STORAGE_KEY]: 'light' }, prefersDark: true })[THEME_ATTRIBUTE],
      ).toBe('light');
    });
  });

  describe('language and direction', () => {
    it('applies a stored Arabic choice: lang="ar", dir="rtl"', () => {
      const page = startPage({ stored: { [LANGUAGE_STORAGE_KEY]: 'ar' } });

      expect(page['lang']).toBe('ar');
      expect(page['dir']).toBe('rtl');
    });

    it('lets a stored English choice win over an Arabic browser', () => {
      const page = startPage({ stored: { [LANGUAGE_STORAGE_KEY]: 'en' }, languages: ['ar-SA'] });

      expect(page['lang']).toBe('en');
      expect(page['dir']).toBe('ltr');
    });

    it('follows the browser when nothing is stored: the first Arabic or English preference', () => {
      expect(startPage({ languages: ['ar-SA', 'en'] })['lang']).toBe('ar');
      expect(startPage({ languages: ['fr-FR', 'ar'] })['lang']).toBe('ar');
      expect(startPage({ languages: ['fr-FR', 'en-GB', 'ar'] })['lang']).toBe('en');
    });

    it('falls back to English for a browser that asks for neither', () => {
      const page = startPage({ languages: ['fr-FR', 'de'] });

      expect(page['lang']).toBe('en');
      expect(page['dir']).toBe('ltr');
    });

    it('ignores a value it does not know, rather than trusting a hand-edited store', () => {
      expect(
        startPage({ stored: { [LANGUAGE_STORAGE_KEY]: 'de' }, languages: ['ar'] })['lang'],
      ).toBe('ar');
    });

    it('still follows the browser when storage throws, as in some privacy modes', () => {
      const page = startPage({ storageThrows: true, languages: ['ar-EG'] });

      expect(page['lang']).toBe('ar');
      expect(page['dir']).toBe('rtl');
      expect(page[THEME_ATTRIBUTE]).toBe('light');
    });

    it('lets the hosted chat and the widget follow the visitor, never a stored admin choice', () => {
      const stored = { [LANGUAGE_STORAGE_KEY]: 'ar' };

      expect(startPage({ path: '/chat/abc', stored, languages: ['en-US'] })['lang']).toBe('en');
      expect(startPage({ path: '/embed/abc', stored, languages: ['en-US'] })['lang']).toBe('en');
      expect(
        startPage({
          path: '/embed/abc',
          stored: { [LANGUAGE_STORAGE_KEY]: 'en' },
          languages: ['ar'],
        })['dir'],
      ).toBe('rtl');
    });

    describe('?lang= on a visitor page (Phase 38.3)', () => {
      it('opens in Arabic, right to left, for an English browser', () => {
        const page = startPage({ path: '/chat/abc', search: '?lang=ar', languages: ['en-US'] });

        expect(page['lang']).toBe('ar');
        expect(page['dir']).toBe('rtl');
      });

      it('opens in English for an Arabic browser', () => {
        const page = startPage({ path: '/chat/abc', search: '?lang=en', languages: ['ar-SA'] });

        expect(page['lang']).toBe('en');
        expect(page['dir']).toBe('ltr');
      });

      it('applies to the widget as well, once its frame address carries it', () => {
        expect(startPage({ path: '/embed/abc', search: '?lang=ar' })['lang']).toBe('ar');
      });

      it('finds it among other parameters', () => {
        expect(startPage({ path: '/chat/abc', search: '?a=1&lang=ar&b=2' })['lang']).toBe('ar');
      });

      it('ignores anything but exactly en or ar, and follows the browser', () => {
        for (const search of ['?lang=xx', '?lang=AR', '?lang=', '?lang=arabic', '?xlang=ar']) {
          expect(startPage({ path: '/chat/abc', search, languages: ['en-US'] })['lang']).toBe('en');
        }

        expect(
          startPage({ path: '/chat/abc', search: '?lang=xx', languages: ['ar'] })['lang'],
        ).toBe('ar');
      });

      it('means nothing on an admin page', () => {
        expect(
          startPage({ path: '/overview', search: '?lang=ar', languages: ['en'] })['lang'],
        ).toBe('en');
        expect(
          startPage({
            path: '/overview',
            search: '?lang=ar',
            stored: { [LANGUAGE_STORAGE_KEY]: 'en' },
          })['lang'],
        ).toBe('en');
      });

      it('still decides when storage throws, and never asks it', () => {
        expect(
          startPage({ path: '/chat/abc', search: '?lang=ar', storageThrows: true })['lang'],
        ).toBe('ar');
      });

      it('beats a stored admin choice', () => {
        expect(
          startPage({
            path: '/chat/abc',
            search: '?lang=en',
            stored: { [LANGUAGE_STORAGE_KEY]: 'ar' },
            languages: ['ar'],
          })['lang'],
        ).toBe('en');
      });
    });

    it('lets the hosted chat and the widget follow the visitor light or dark, never a stored admin theme', () => {
      const stored = { [THEME_STORAGE_KEY]: 'dark' };

      expect(startPage({ path: '/chat/abc', stored, prefersDark: false })[THEME_ATTRIBUTE]).toBe(
        'light',
      );
      expect(startPage({ path: '/embed/abc', stored, prefersDark: false })[THEME_ATTRIBUTE]).toBe(
        'light',
      );
      expect(
        startPage({
          path: '/embed/abc',
          stored: { [THEME_STORAGE_KEY]: 'light' },
          prefersDark: true,
        })[THEME_ATTRIBUTE],
      ).toBe('dark');
      // An admin page still honours the stored choice.
      expect(startPage({ path: '/overview', stored, prefersDark: false })[THEME_ATTRIBUTE]).toBe(
        'dark',
      );
    });
  });

  describe('reduce transparency (Phase 39.2a)', () => {
    it('stamps the solid twin before first paint when the person chose it', () => {
      expect(
        startPage({ stored: { [TRANSPARENCY_STORAGE_KEY]: 'reduced' } })[TRANSPARENCY_ATTRIBUTE],
      ).toBe('reduced');
    });

    it('keeps glass otherwise, including for a value it does not know', () => {
      expect(startPage()[TRANSPARENCY_ATTRIBUTE]).toBeUndefined();
      expect(
        startPage({ stored: { [TRANSPARENCY_STORAGE_KEY]: 'full' } })[TRANSPARENCY_ATTRIBUTE],
      ).toBeUndefined();
      expect(
        startPage({ stored: { [TRANSPARENCY_STORAGE_KEY]: 'yes' } })[TRANSPARENCY_ATTRIBUTE],
      ).toBeUndefined();
    });

    it('never applies a stored admin choice to the visitor pages (they follow the device)', () => {
      const stored = { [TRANSPARENCY_STORAGE_KEY]: 'reduced' };

      expect(startPage({ path: '/chat/abc', stored })[TRANSPARENCY_ATTRIBUTE]).toBeUndefined();
      expect(startPage({ path: '/embed/abc', stored })[TRANSPARENCY_ATTRIBUTE]).toBeUndefined();
    });

    it('degrades to glass, and still sets the theme and language, when storage throws', () => {
      const page = startPage({ storageThrows: true, languages: ['ar'] });

      expect(page[TRANSPARENCY_ATTRIBUTE]).toBeUndefined();
      expect(page['lang']).toBe('ar');
      expect(page[THEME_ATTRIBUTE]).toBe('light');
    });
  });

  it('starts the entry art once, without fetching it on workspace or visitor pages', () => {
    for (const path of [
      '/sign-in',
      '/create-account',
      '/forgot-password',
      '/reset-password',
      '/accept-invitation',
      '/workspace',
    ]) {
      expect(boot({ path }).preloads.filter((link) => link.as === 'image')).toEqual([
        { rel: 'preload', as: 'image', type: 'image/webp', href: '/media/voice-thread.webp' },
      ]);
    }
    for (const path of [
      '/overview',
      '/workspace-settings',
      '/chat/abc',
      '/embed/abc',
      '/conversations',
    ]) {
      expect(boot({ path }).preloads.filter((link) => link.as === 'image')).toEqual([]);
    }
  });

  describe('font preload for the first paint (Phase 39.2a, Phase 38 note 1)', () => {
    it('preloads only Geist Latin on an English page', () => {
      expect(hrefs({ path: '/overview' })).toEqual([GEIST]);
    });

    it('adds Arabic 400 on an Arabic page, admin or visitor', () => {
      expect(hrefs({ path: '/overview', stored: { [LANGUAGE_STORAGE_KEY]: 'ar' } })).toEqual([
        GEIST,
        ARABIC_400,
      ]);
      expect(hrefs({ path: '/chat/abc', search: '?lang=ar' })).toEqual([GEIST, ARABIC_400]);
    });

    it('fetches both at high priority on an Arabic page', () => {
      expect(
        boot({ stored: { [LANGUAGE_STORAGE_KEY]: 'ar' } }).preloads.map((l) => l.fetchPriority),
      ).toEqual(['high', 'high']);
    });

    it('adds Arabic 400 on the English inbox, where customers often write in Arabic', () => {
      // Low there: on an English page it must not slow the bundle on a slow link.
      expect(boot({ path: '/conversations' }).preloads.map((l) => l.fetchPriority)).toEqual([
        'high',
        'low',
      ]);
      expect(hrefs({ path: '/conversations' })).toEqual([GEIST, ARABIC_400]);
      expect(hrefs({ path: '/conversations/0193' })).toEqual([GEIST, ARABIC_400]);
      expect(hrefs({ path: '/conversations-archive' })).toEqual([GEIST]);
    });

    it('writes real font preloads: as=font, woff2, anonymous CORS (else the font is fetched twice)', () => {
      for (const link of boot({ path: '/conversations' }).preloads) {
        expect(link).toEqual(
          expect.objectContaining({
            rel: 'preload',
            as: 'font',
            type: 'font/woff2',
            crossOrigin: 'anonymous',
          }),
        );
      }
    });

    it('names exactly the URLs the stylesheet uses, so one download serves both', () => {
      expect(FONTS_SCSS).toContain(`url('${GEIST}')`);
      expect(FONTS_SCSS).toContain(
        "url('/fonts/ibm-plex-sans-arabic/ibm-plex-sans-arabic-arabic-#{$weight}.v1.woff2')",
      );
      expect(ARABIC_400.replace('400', '#{$weight}')).toBe(
        '/fonts/ibm-plex-sans-arabic/ibm-plex-sans-arabic-arabic-#{$weight}.v1.woff2',
      );
    });

    it('still sets the theme, language and direction when the head refuses a link', () => {
      const attributes: Record<string, string> = {};
      const run = new Function(
        'document',
        'localStorage',
        'window',
        'location',
        'navigator',
        INLINE_SCRIPTS[0],
      );
      run(
        {
          documentElement: {
            setAttribute: (name: string, value: string) => (attributes[name] = value),
          },
          createElement: () => {
            throw new Error('no DOM');
          },
          head: null,
        },
        { getItem: () => null },
        { matchMedia: () => ({ matches: false }) },
        { pathname: '/overview', search: '' },
        { languages: ['ar'], language: 'ar' },
      );

      expect(attributes['lang']).toBe('ar');
      expect(attributes['dir']).toBe('rtl');
      expect(attributes[THEME_ATTRIBUTE]).toBe('light');
    });
  });
});
