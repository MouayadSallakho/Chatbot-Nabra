import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, provideRouter } from '@angular/router';
import { PermissionService } from '@app/core/authorization/permission-service';
import { WorkspaceContextService } from '@app/core/workspace/workspace-context-service';
import { StockWaitlist } from './stock-waitlist';

describe('StockWaitlist', () => {
  const tenant = signal('store-one');
  let fixture: ComponentFixture<StockWaitlist>;
  let http: HttpTestingController;
  const control = <T extends HTMLElement>(name: string) =>
    (fixture.nativeElement as HTMLElement).querySelector<T>(`[data-testid="${name}"]`)!;
  function mount(
    permissions = ['customers.view', 'marketing.view'],
    query: Record<string, string> = {},
  ) {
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
    TestBed.inject(ActivatedRoute).snapshot.queryParams = query;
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

  const permissions = ['customers.view', 'marketing.view', 'marketing.manage'];
  const path = '/api/tenants/store-one/marketing/stock-alerts/batches';
  const eventId = 'DEC.38-02';
  const prepared = {
    eventId,
    variant: 'SHOE-38',
    quantity: 2,
    status: 'prepared',
    selectedCount: 2,
    simulatedCount: 0,
    skippedCount: 0,
    page: 1,
    pageSize: 50,
    preparedAt: '2026-12-04T12:00:00Z',
    completedAt: null,
    replayed: false,
    items: ['Samer', 'Lina'].map((displayName, i) => ({
      customerId: '00000000-0000-0000-0000-00000000000' + i,
      displayName,
      requestedAt: '2026-12-04T11:00:00Z',
      status: 'pending',
      reason: null,
    })),
  };
  const completed = {
    ...prepared,
    status: 'completed',
    completedAt: '2026-12-04T12:05:00Z',
    simulatedCount: 1,
    skippedCount: 1,
    items: [
      { ...prepared.items[0], status: 'skipped', reason: 'withdrawn' },
      { ...prepared.items[1], status: 'simulated' },
    ],
  };

  it('prepares two requests, shows the withdrawal at run time, and replays the original update', async () => {
    mount(permissions);
    edit('waitlist-team-variant', 'SHOE-38');
    edit('waitlist-quantity', '2');
    edit('stock-batch-reference', eventId);
    control('stock-batch-prepare').click();
    const first = http.expectOne({ method: 'POST', url: path });
    const payload = { eventId, variant: 'SHOE-38', quantity: 2 };
    expect(first.request.body).toEqual(payload);
    first.flush(prepared);
    await render();
    expect(control('stock-batch-rows').textContent).toContain('Awaiting simulation');
    control('stock-batch-run').click();
    http.expectOne({ method: 'POST', url: path + '/' + eventId + '/run' }).flush(completed);
    await render();
    const rows = control('stock-batch-rows');
    expect(rows.querySelector('[data-outcome="skipped"]')?.textContent).toContain('Samer');
    expect(rows.textContent).toContain('Customer withdrew before the simulation ran');
    expect(rows.querySelector('[data-outcome="simulated"]')?.textContent).toContain('Lina');
    expect(control('stock-batch-run')).toBeNull();
    expect(control('stock-batch-simulated-count').textContent?.trim()).toBe('1');
    control('stock-batch-prepare').click();
    const replay = http.expectOne({ method: 'POST', url: path });
    expect(replay.request.body).toEqual(payload);
    replay.flush({ ...completed, replayed: true });
    await render();
    expect(control('stock-batch-replay-status').textContent).toContain('already recorded');
    expect(control('stock-batch-simulated-count').textContent?.trim()).toBe('1');
  });

  it('reopens a saved batch by link for read-only staff and accepts no write actions', async () => {
    mount(['marketing.view', 'customers.view'], { batch: eventId, workspace: 'store-one' });
    http.expectOne({ method: 'GET', url: path + '/' + eventId + '?page=1' }).flush(prepared);
    await render();
    expect(control<HTMLInputElement>('stock-batch-reference').value).toBe(eventId);
    expect(control<HTMLInputElement>('waitlist-team-variant').value).toBe('SHOE-38');
    expect(control<HTMLInputElement>('waitlist-quantity').value).toBe('2');
    expect(control('stock-batch-rows').textContent).toContain('Samer');
    expect(control('stock-batch-prepare')).toBeNull();
    expect(control('stock-batch-run')).toBeNull();
    edit('stock-batch-reference', '..');
    expect(control<HTMLButtonElement>('stock-batch-lookup').disabled).toBe(true);
    expect(control('stock-batch-result')).toBeNull();
  });

  it('can recover a lost run confirmation without issuing another write', async () => {
    mount(permissions);
    edit('stock-batch-reference', eventId);
    control('stock-batch-lookup').click();
    http.expectOne({ method: 'GET', url: path + '/' + eventId + '?page=1' }).flush(prepared);
    await render();
    control('stock-batch-run').click();
    control('stock-batch-run').click();
    http
      .expectOne({ method: 'POST', url: path + '/' + eventId + '/run' })
      .flush({}, { status: 503, statusText: 'Unavailable' });
    await render();
    expect(fixture.nativeElement.textContent).toContain('outcome could not be confirmed');
    expect(control('stock-batch-run')).toBeNull();
    control('stock-batch-lookup').click();
    http.expectOne({ method: 'GET', url: path + '/' + eventId + '?page=1' }).flush(completed);
    await render();
    expect(control('stock-batch-simulated-count').textContent?.trim()).toBe('1');
  });

  it('explains changed-payload conflicts and ignores an earlier lookup after the tenant switches', async () => {
    mount(permissions, { batch: eventId, workspace: 'another-workspace' });
    expect(control<HTMLInputElement>('stock-batch-reference').value).toBe('');
    edit('waitlist-team-variant', 'ANOTHER-SIZE');
    edit('stock-batch-reference', eventId);
    control('stock-batch-prepare').click();
    http
      .expectOne({ method: 'POST', url: path })
      .flush({}, { status: 409, statusText: 'Conflict' });
    await render();
    expect(fixture.nativeElement.textContent).toContain('different restock details');
    control('stock-batch-lookup').click();
    const previous = http.expectOne({ method: 'GET', url: path + '/' + eventId + '?page=1' });
    tenant.set('store-two');
    fixture.detectChanges();
    previous.flush(completed);
    await render();
    expect(control('stock-batch-result')).toBeNull();
    expect(control<HTMLInputElement>('stock-batch-reference').value).toBe('');
  });
});
