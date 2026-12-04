import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { PermissionService } from '@app/core/authorization/permission-service';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { MarketingHome } from './marketing-home';
import { visibleNavItems } from '@app/layout/navigation';
import { Journey } from './studio-api';

const journey: Journey = {
  key: 'back-in-stock',
  titleEn: 'Back in stock',
  titleAr: 'عودة المخزون',
  channel: 'whatsapp',
  purpose: 'stock-alert',
  trigger: 'stock-requested',
  defaultDelayMinutes: 0,
  conversionKind: 'purchase-confirmed',
  eventKinds: ['stock-requested', 'consent-granted', 'consent-withdrawn'],
};
describe('Marketing workspace access', () => {
  const tenant = signal('one');
  const held = signal<string[]>([]);
  function mount(permissions: string[]) {
    tenant.set('one');
    held.set(permissions);
    TestBed.configureTestingModule({
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        provideRouter([]),
        { provide: WorkspaceContextService, useValue: { tenantId: tenant } },
        {
          provide: PermissionService,
          useValue: { tenantId: tenant, has: (p: string) => held().includes(p) },
        },
      ],
    });
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(MarketingHome);
    fixture.detectChanges();
    const app = fixture.nativeElement as HTMLElement;
    return { fixture, http, app };
  }
  it('requires both customer and marketing read permissions in direct links and navigation', () => {
    for (const permissions of [
      ['marketing.view'],
      ['customers.view'],
      ['customers.view', 'marketing.view'],
    ]) {
      expect(
        visibleNavItems((...codes) => codes.some((p) => permissions.includes(p))).some(
          (n) => n.path === 'marketing',
        ),
      ).toBe(permissions.length === 2);
    }
    const { app, http } = mount(['marketing.view']);
    expect(app.querySelector('app-studio-workspace')).toBeNull();
    http.verify();
  });
  it('discards late results of the previous workspace and hides edits from a reader', async () => {
    const { app, http, fixture } = mount(['marketing.view', 'customers.view']);
    const old = http.match((r) => r.url.includes('/tenants/one/'));
    expect(old).toHaveLength(3);
    tenant.set('two');
    fixture.detectChanges();
    const fresh = http.match((r) => r.url.includes('/tenants/two/'));
    const complete = (requests: typeof fresh, name: string) =>
      requests.forEach((req) => {
        if (req.request.url.endsWith('/catalog')) req.flush([journey]);
        else if (req.request.url.endsWith('/settings'))
          req.flush({ stopped: false, frequencyCap: 10, channelCap: 5, currency: 'USD' });
        else
          req.flush([
            {
              id: name,
              status: 'draft',
              version: 1,
              spec: { name, journey: journey.key, channel: 'whatsapp' },
            },
          ]);
      });
    expect(fresh).toHaveLength(3);
    complete(fresh, 'Current draft');
    complete(old, 'Previous draft');
    await vi.waitFor(() => {
      fixture.detectChanges();
      expect(app.textContent).toContain('Current draft');
    });
    expect(app.textContent).not.toContain('Previous draft');
    expect(app.querySelector('[data-testid=studio-new]')).toBeNull();
    http.verify();
  });
});
