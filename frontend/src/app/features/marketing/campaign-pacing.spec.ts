import { HttpErrorResponse, HttpHeaders } from '@angular/common/http';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { PermissionService } from '@app/core/authorization/permission-service';
import { CampaignReview } from './campaign-review';
import { StudioApi } from './studio-api';

describe('Manual campaign pacing', () => {
  it('keeps the approved campaign and its saved delivery metrics during Retry-After, then enables an explicit retry', async () => {
    const campaign = {
      id: 'c',
      version: 2,
      status: 'approved',
      spec: {
        name: 'Spring',
        channel: 'whatsapp',
        templateVersion: 'v2',
        language: 'en',
        currency: 'USD',
        subject: 'SHOE',
        budgetMinor: 1000,
        scheduledAt: null,
      },
    };
    const report = {
      selected: 101,
      delivered: 100,
      control: 0,
      waiting: 1,
      unknown: 0,
      rejected: 0,
      skipped: 0,
      estimatedMinor: 101,
      spentMinor: 100,
      conversions: 0,
      revenue: 0,
      refunds: 0,
      rows: [],
      audit: [],
      controlConversions: 0,
      replies: 0,
      handoffs: 0,
      netRevenue: {},
    };
    const run = vi
      .fn()
      .mockRejectedValue(
        new HttpErrorResponse({
          status: 429,
          headers: new HttpHeaders({ 'Retry-After': '1' }),
          error: { code: 'marketing.bulk.paced' },
        }),
      );
    const api = {
      run,
      campaign: async () => campaign,
      report: async () => report,
      preview: async () => ({
        total: 0,
        rows: [],
        eligible: 0,
        waiting: 0,
        excluded: 0,
        control: 0,
      }),
    };
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        { provide: StudioApi, useValue: api },
        { provide: PermissionService, useValue: { has: () => true } },
      ],
    });
    const f = TestBed.createComponent(CampaignReview);
    f.componentRef.setInput('campaign', campaign);
    f.componentRef.setInput('tenant', 'tenant');
    f.componentRef.setInput('journeyName', 'Seasonal launch');
    f.componentRef.setInput('attributionDays', 7);
    f.detectChanges();
    const app = f.nativeElement as HTMLElement;
    const control = (name: string) => app.querySelector<HTMLElement>('[data-testid=' + name + ']');
    await vi.waitFor(() => {
      f.detectChanges();
      expect(control('studio-delivered')?.textContent?.trim()).toBe('100');
    });
    const button = control('studio-run') as HTMLButtonElement;
    button.click();
    await vi.waitFor(() => {
      f.detectChanges();
      expect(control('studio-paced')?.textContent).toContain('next group');
    });
    expect(button.disabled).toBe(true);
    expect(control('studio-delivered')?.textContent?.trim()).toBe('100');
    expect(control('studio-paced')?.textContent).toContain('scheduled start');
    button.click();
    expect(run).toHaveBeenCalledTimes(1);
    await vi.waitFor(
      () => {
        f.detectChanges();
        expect(button.disabled).toBe(false);
      },
      { timeout: 2500 },
    );
    expect(run).toHaveBeenCalledTimes(1);
  });
});
