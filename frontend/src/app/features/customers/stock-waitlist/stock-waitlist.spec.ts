import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { PermissionService } from '@app/core/authorization/permission-service';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { StockWaitlist } from './stock-waitlist';

describe('StockWaitlist', () => {
  const tenant = signal('store-one');
  let fixture: ComponentFixture<StockWaitlist>;
  let http: HttpTestingController;
  const control = <T extends HTMLElement>(name: string) =>
    (fixture.nativeElement as HTMLElement).querySelector<T>(`[data-testid="${name}"]`)!;
  function mount(permissions = ['customers.view', 'marketing.view']) {
    tenant.set('store-one');
    TestBed.configureTestingModule({
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: WorkspaceContextService, useValue: { tenantId: tenant } },
        {
          provide: PermissionService,
          useValue: { has: (permission: string) => permissions.includes(permission) },
        },
      ],
    });
    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(StockWaitlist);
    fixture.detectChanges();
  }

  function edit(name: string, value: string) {
    const input = control<HTMLInputElement>(name);
    input.value = value;
    input.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  }
  async function render() {
    await fixture.whenStable();
    fixture.detectChanges();
  }

  afterEach(() => http.verify());

  it('distinguishes the selected sample from excluded records and drops a stale response after an edit', async () => {
    mount();
    edit('waitlist-team-variant', 'SHOE-38');
    control('waitlist-preview').click();
    const response = http.expectOne(
      (r) => r.params.get('variant') === 'SHOE-38' && r.params.get('quantity') === '1',
    );
    const body = {
      variant: 'SHOE-38',
      quantity: 1,
      total: 3,
      eligibleCount: 1,
      excludedCount: 2,
      page: 1,
      pageSize: 50,
      items: [
        {
          customerId: '111aaaaa-1111-1111-1111-123412345678',
          displayName: 'Amal',
          requestedAt: '2026-12-04T11:10:00Z',
          reason: null,
        },
        {
          customerId: '111aaaaa-1111-1111-1111-432187654321',
          displayName: null,
          requestedAt: null,
          reason: 'withdrawn',
        },
        {
          customerId: '111aaaaa-1111-1111-1111-555511112222',
          displayName: 'Lina',
          requestedAt: null,
          reason: 'insufficient_stock',
        },
      ],
    };
    response.flush(body);
    await render();
    expect(control('waitlist-eligible').textContent).toContain('Amal');
    const excluded = control('waitlist-excluded').textContent ?? '';
    expect(excluded).toContain('87654321');
    expect(excluded).toContain('Request withdrawn');
    expect(excluded).toContain('Earlier requests use all available units');
    expect(excluded).not.toContain('Amal');
    control('waitlist-preview').click();
    const stale = http.expectOne((r) => r.params.get('variant') === 'SHOE-38');
    edit('waitlist-quantity', '0');
    stale.flush(body);
    await render();
    expect(control('waitlist-team-result')).toBeNull();
    expect(control<HTMLButtonElement>('waitlist-preview').disabled).toBe(false);
    control('waitlist-preview').click();
    const emptyStock = http.expectOne((r) => r.params.get('quantity') === '0');
    emptyStock.flush({
      ...body,
      quantity: 0,
      eligibleCount: 0,
      excludedCount: 3,
      items: body.items.map((row) => ({ ...row, reason: row.reason ?? 'insufficient_stock' })),
    });
    await render();
    expect(control('waitlist-excluded').textContent).toContain('No units available for this size');
  });

  it('hides the audience form from staff who only have marketing access', () => {
    mount(['marketing.view']);
    expect(control('waitlist-team-variant')).toBeNull();
    expect(fixture.nativeElement.textContent).toContain('need access');
  });
});
