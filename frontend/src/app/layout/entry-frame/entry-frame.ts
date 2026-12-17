import { ChangeDetectionStrategy, Component, Injectable, inject, input } from '@angular/core';
import {
  APP_LANGUAGES,
  AppLanguage,
  LANGUAGE_ENDONYMS,
  directionOf,
} from '@app/core/i18n/language';
import { LanguageService } from '@app/core/i18n/language-service';
import { RouteFocus } from '@app/core/navigation/route-focus';
import { BrandLockup } from '@app/shared/brand-mark/brand-lockup';
import { BRAND_MARK } from '@app/shared/brand-mark/brand-geometry';
import { Segmented } from '@app/shared/segmented/segmented';

/**
 * Whether the mark's signature moment is still to be played on this page load.
 *
 * Once per load, not once per screen: somebody moving between sign-in and
 * registration sees the illustration arrive on the first frame and remain still
 * after that. A moment that replays on every click stops being one.
 */
@Injectable({ providedIn: 'root' })
export class EntrySignature {
  private played = false;

  /** True the first time it is asked on this page load, false after. */
  claim(): boolean {
    const first = !this.played;
    this.played = true;

    return first;
  }
}

/** Shared entry with optional artwork and immediate access to the form in either language. */
@Component({
  selector: 'app-entry-frame',
  changeDetection: ChangeDetectionStrategy.OnPush,
  imports: [BrandLockup, Segmented],
  templateUrl: './entry-frame.html',
  styleUrl: './entry-frame.scss',
})
export class EntryFrame {
  private readonly language = inject(LanguageService);

  constructor() {
    // Focus follows the reader to the next page's heading, as in the shell.
    inject(RouteFocus);
  }

  /** Whether to offer English / العربية. Off while a reload would lose something. */
  readonly languageSwitch = input(true);

  protected readonly current = this.language.current;

  protected readonly languages = APP_LANGUAGES.map((value) => ({
    value,
    name: LANGUAGE_ENDONYMS[value],
    dir: directionOf(value),
  }));

  protected readonly settle = inject(EntrySignature).claim();

  protected readonly mark = BRAND_MARK;

  protected choose(language: AppLanguage): void {
    void this.language.choose(language);
  }
}
