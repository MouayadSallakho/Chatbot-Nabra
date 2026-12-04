import { TestBed } from '@angular/core/testing';
import { CampaignHoldoutResults } from './campaign-holdout-results';

describe('Holdout conversion results', () => {
  it('compares all assigned people by approved version and leaves the difference blank when a group is empty', () => {
    const fixture = TestBed.createComponent(CampaignHoldoutResults);
    fixture.componentRef.setInput('results', [
      {
        version: 1,
        treatmentAssigned: 300,
        treatmentConverted: 30,
        controlAssigned: 100,
        controlConverted: 6,
      },
      {
        version: 2,
        treatmentAssigned: 2,
        treatmentConverted: 0,
        controlAssigned: 0,
        controlConverted: 0,
      },
    ]);
    fixture.detectChanges();
    const rows = (fixture.nativeElement as HTMLElement).querySelectorAll('article');
    const get = (i: number, key: string) =>
      rows[i]
        .querySelector('[data-testid=holdout-' + key + ']')!
        .textContent!.trim()
        .replace(/\s+/g, ' ');
    expect(get(0, 'treatment')).toMatch(/30\s*\/\s*300.*10%/);
    expect(get(0, 'control')).toMatch(/6\s*\/\s*100.*6%/);
    expect(get(0, 'difference')).toBe('+4');
    expect(get(1, 'treatment')).toMatch(/0%/);
    expect(get(1, 'control')).toMatch(/—/);
    expect(get(1, 'difference')).toBe('—');
  });
});
