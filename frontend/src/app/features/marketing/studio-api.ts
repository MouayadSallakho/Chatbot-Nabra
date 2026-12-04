import { HttpClient } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { firstValueFrom } from 'rxjs';

export interface Journey {
  key: string;
  titleEn: string;
  titleAr: string;
  channel: string;
  purpose: string;
  trigger: string;
  defaultDelayMinutes: number;
  conversionKind: string;
  attributionDays?: number;
  eventKinds: string[];
}

export interface CampaignSpec {
  name: string;
  journey: string;
  subject: string;
  channel: string;
  message: string;
  variantBMessage?: string | null;
  scheduledAt: string | null;
  delayMinutes: number | null;
  budgetMinor: number;
  unitCostMinor: number;
  currency: string;
  frequencyCap: number;
  channelCap: number;
  quietStart: number;
  quietEnd: number;
  holdoutPercent: number;
  templateApproved: boolean;
  templateVersion: string;
  language: string;
}

export interface StudioSettings {
  stopped: boolean;
  frequencyCap: number;
  channelCap: number;
  dailyBudgetMinor: number | null;
  currency: string;
}
export interface Campaign {
  id: string;
  version: number;
  status: string;
  spec: CampaignSpec;
  createdAt: string;
  updatedAt: string;
  approvedAt: string | null;
}

export interface Contact {
  customerId: string;
  displayName: string | null;
}
export interface LocalExample extends Contact {
  subject: string;
  channel: string;
  journey: string;
}
export interface EventData {
  channel?: string;
  purpose?: string;
  identity?: string;
  evidence?: string;
  source?: string;
  reference?: string;
  relatedReference?: string;
  amount?: number;
  currency?: string;
  quantity?: number;
  expiresAt?: string;
  timeZone?: string;
  language?: string;
  text?: string;
}
export interface LocalEvent {
  eventId: string;
  customerId: string | null;
  subject: string;
  kind: string;
  occurredAt: string;
  data: EventData;
}
export interface Decision extends Contact {
  status: string;
  reason: string | null;
  dueAt?: string | null;
  triggerEventId?: string | null;
}
export interface Preview {
  total: number;
  eligible: number;
  waiting: number;
  excluded: number;
  control: number;
  rows: Decision[];
}
export interface Receipt extends Decision {
  deliveryId: string;
  attempts: number;
  at: string;
}
export interface Audit {
  action: string;
  at: string;
  version: number;
}
export interface CampaignServiceMetrics {
  attemptedPeople: number;
  deliveredPeople: number;
  repliedPeople: number;
  withdrawnPeople: number;
  complaintPeople: number;
  staffReplySamples: number;
  averageFirstStaffReplySeconds: number | null;
}

export interface Report {
  holdout?: HoldoutResult[] | null;
  service?: CampaignServiceMetrics | null;
  experiment?: {
    version: number;
    arm: 'A' | 'B';
    assigned: number;
    delivered: number;
    converted: number;
  }[];
  selected: number;
  delivered: number;
  control: number;
  waiting: number;
  unknown: number;
  rejected: number;
  skipped: number;
  estimatedMinor: number;
  spentMinor: number;
  conversions: number;
  revenue: number;
  refunds: number;
  rows: Receipt[];
  audit: Audit[];
  controlConversions: number;
  replies: number;
  handoffs: number;
  netRevenue: Record<string, number>;
}
export type Lifecycle = 'approve' | 'pause' | 'resume';
export interface HoldoutResult {
  version: number;
  treatmentAssigned: number;
  treatmentConverted: number;
  controlAssigned: number;
  controlConverted: number;
}
export type ProviderOutcome = 'delivered' | 'temporary' | 'unknown' | 'rejected';

@Injectable()
export class StudioApi {
  private readonly http = inject(HttpClient);
  private base(tenant: string) {
    return '/api/tenants/' + encodeURIComponent(tenant) + '/marketing/studio';
  }
  private get<T>(tenant: string, route: string, params: Record<string, string | number> = {}) {
    return firstValueFrom(this.http.get<T>(this.base(tenant) + route, { params }));
  }
  private post<T>(tenant: string, route: string, data: object) {
    return firstValueFrom(this.http.post<T>(this.base(tenant) + route, data));
  }
  catalog(t: string) {
    return this.get<Journey[]>(t, '/catalog');
  }
  campaigns(t: string) {
    return this.get<Campaign[]>(t, '/campaigns');
  }
  campaign(t: string, id: string) {
    return this.get<Campaign>(t, '/campaigns/' + encodeURIComponent(id));
  }
  settings(t: string) {
    return this.get<StudioSettings>(t, '/settings');
  }
  stop(t: string, stopped: boolean) {
    return this.post<StudioSettings>(t, '/settings', { stopped });
  }
  policy(t: string, settings: StudioSettings) {
    return this.post<StudioSettings>(t, '/settings', {
      ...settings,
      clearBudget: settings.dailyBudgetMinor == null,
    });
  }
  create(t: string, spec: CampaignSpec, requestId: string) {
    return this.post<Campaign>(t, '/campaigns', { ...spec, requestId });
  }
  update(t: string, c: Campaign, spec: CampaignSpec) {
    return firstValueFrom(
      this.http.put<Campaign>(this.base(t) + '/campaigns/' + c.id, { version: c.version, spec }),
    );
  }
  action(t: string, c: Campaign, action: Lifecycle) {
    return this.post<Campaign>(t, '/campaigns/' + c.id + '/' + action, { version: c.version });
  }
  run(t: string, c: Campaign, outcome: ProviderOutcome, limit: number) {
    return this.post<Report>(t, '/campaigns/' + c.id + '/run', {
      version: c.version,
      outcome,
      limit,
    });
  }
  reconcile(t: string, c: Campaign) {
    return this.post<Report>(t, '/campaigns/' + c.id + '/reconcile', { version: c.version });
  }
  preview(t: string, id: string, offset = 0) {
    return this.get<Preview>(t, '/campaigns/' + id + '/preview', { offset });
  }
  report(t: string, id: string, offset = 0) {
    return this.get<Report>(t, '/campaigns/' + id + '/report', { offset });
  }
  example(t: string, journey: string, reference: string) {
    return this.post<LocalExample>(t, '/examples/' + encodeURIComponent(journey), { reference });
  }
  contacts(t: string, search = '') {
    return this.get<Contact[]>(t, '/contacts', { search });
  }
  contact(t: string, displayName: string) {
    return this.post<Contact>(t, '/contacts', { displayName });
  }
  event(t: string, event: LocalEvent) {
    return this.post<unknown>(t, '/events', event);
  }
  events(t: string, subject: string, customerId: string) {
    const params: Record<string, string> = {};
    if (subject) params['subject'] = subject;
    if (customerId) params['customerId'] = customerId;
    return this.get<LocalEvent[]>(t, '/events', params);
  }
}
