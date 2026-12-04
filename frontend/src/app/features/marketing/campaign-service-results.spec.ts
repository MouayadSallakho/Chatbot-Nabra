import { TestBed } from '@angular/core/testing';
import { CampaignServiceResults } from './campaign-service-results';
import { CampaignServiceMetrics } from './studio-api';

describe('Campaign service results', () => {
  function mount(service?: CampaignServiceMetrics) {
    const fixture = TestBed.createComponent(CampaignServiceResults);
    fixture.componentRef.setInput('service', service);
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const value = (key: string) =>
      root
        .querySelector('[data-testid="service-' + key + '"]')
        ?.textContent?.trim()
        .replace(/\s+/g, ' ');
    return { fixture, value };
  }

  it('uses attempted people for delivery and confirmed recipients for response, withdrawal and complaint rates', () => {
    const { value } = mount({
      attemptedPeople: 6,
      deliveredPeople: 4,
      repliedPeople: 2,
      withdrawnPeople: 1,
      complaintPeople: 0,
      staffReplySamples: 2,
      averageFirstStaffReplySeconds: 90,
    });
    expect(value('delivered')).toMatch(/4\s*\/\s*6.*66\.7%/);
    expect(value('replied')).toMatch(/2\s*\/\s*4.*50%/);
    expect(value('withdrawn')).toMatch(/1\s*\/\s*4.*25%/);
    expect(value('complaints')).toMatch(/0\s*\/\s*4.*0%/);
    expect(value('first-reply')).toBe('1.5 minutes');
    expect(value('samples')).toBe('2');
  });

  it('keeps missing metrics and rates without a denominator blank while showing an observed zero', () => {
    const { fixture, value } = mount();
    expect(value('delivered')).toBe('—');
    expect(value('samples')).toBe('—');
    fixture.componentRef.setInput('service', {
      attemptedPeople: 2,
      deliveredPeople: 0,
      repliedPeople: 0,
      withdrawnPeople: 0,
      complaintPeople: 0,
      staffReplySamples: 0,
      averageFirstStaffReplySeconds: null,
    });
    fixture.detectChanges();
    expect(value('delivered')).toMatch(/0\s*\/\s*2.*0%/);
    expect(value('replied')).toBe('—');
    expect(value('first-reply')).toBe('—');
    expect(value('samples')).toBe('0');
  });
});
