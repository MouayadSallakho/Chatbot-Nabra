import { HttpClient, HttpParams } from '@angular/common/http';
import { Injectable, inject } from '@angular/core';
import { Observable, map } from 'rxjs';
import { Versioned, withEntityTag } from '@app/core/api/versioned';
import type { AgentExperienceRead, ExperienceSettings } from './experience/experience-settings';

/** The lifecycle states the backend publishes, spelled exactly as it spells them. */
export type AiAgentStatus = 'Draft' | 'Active' | 'Disabled';

/** One channel an agent answers on, exactly as the agent reads publish it. */
export interface AiAgentChannel {
  readonly kind: 'WebChat' | 'WhatsApp';
  readonly id: string;
  /** The channel's own status (`Draft`, `Active`, `Disabled`), not the agent's. */
  readonly status: string;
}

/** One agent, in full. What the detail endpoint returns. */
export interface AiAgent {
  readonly id: string;
  readonly tenantId: string;
  readonly name: string;
  readonly instructions: string;
  readonly status: AiAgentStatus;
  readonly createdAt: string;
  readonly updatedAt: string;

  /**
   * Where it answers. On the reads only: a write answers with its seven fields,
   * so absent says nothing about whether the agent is on a channel.
   */
  readonly channels?: readonly AiAgentChannel[];
}

/** One agent as the list publishes it. No instructions -- see the backend contract. */
export interface AiAgentSummary {
  readonly id: string;
  readonly tenantId: string;
  readonly name: string;
  readonly status: AiAgentStatus;
  readonly createdAt: string;
  readonly updatedAt: string;

  /** Where it answers. Only the kinds the reader may see are included. */
  readonly channels: readonly AiAgentChannel[];
}

/** One page of agents. */
export interface AiAgentPage {
  readonly items: readonly AiAgentSummary[];
  readonly page: number;
  readonly pageSize: number;
  readonly totalCount: number;
}

/** What the preview endpoint answers with. One field. */
export interface AiAgentPreview {
  readonly reply: string;
}

/** How many agents a page may hold. Mirrors the backend's own bound. */
export const MAX_PAGE_SIZE = 100;

/** The page size the list asks for. */
export const DEFAULT_PAGE_SIZE = 20;

/**
 * The AI agent endpoints.
 *
 * <strong>Entity tags are captured here and nowhere else.</strong> Every call
 * that returns an agent reads the `ETag` response header and hands it back
 * beside the body, and every mutation requires the caller to supply one as
 * `If-Match`. That is what makes the precondition impossible to forget: the
 * method signature will not compile without it.
 *
 * <strong>The tag is opaque.</strong> Nothing here parses it, compares it,
 * strips its quotes or constructs one. It is a string the server produced and
 * the server will interpret; the moment a client starts deriving them, the
 * concurrency guarantee is gone.
 *
 * <strong>Preview takes no tag.</strong> It reads the agent and changes nothing,
 * so there is no write to protect and no version to advance. Requiring one would
 * teach callers the wrong thing about what the endpoint does.
 */
@Injectable()
export class AiAgentApi {
  private readonly http = inject(HttpClient);

  /** Reads one page of the workspace's agents. */
  list(
    tenantId: string,
    page: number = 1,
    pageSize: number = DEFAULT_PAGE_SIZE,
  ): Observable<AiAgentPage> {
    const params = new HttpParams().set('page', page).set('pageSize', pageSize);

    return this.http.get<AiAgentPage>(this.agentsUrl(tenantId), { params });
  }

  /** Reads one agent, with the tag needed to change it. */
  get(tenantId: string, aiAgentId: string): Observable<Versioned<AiAgent>> {
    return this.http
      .get<AiAgent>(this.agentUrl(tenantId, aiAgentId), { observe: 'response' })
      .pipe(map(withEntityTag));
  }

  /**
   * Creates an agent.
   *
   * No `If-Match`: there is no previous version of something that does not exist
   * yet. The tag that comes back is what lets the editor save immediately
   * without re-reading.
   */
  create(
    tenantId: string,
    request: { name: string; instructions: string },
  ): Observable<Versioned<AiAgent>> {
    return this.http
      .post<AiAgent>(this.agentsUrl(tenantId), request, { observe: 'response' })
      .pipe(map(withEntityTag));
  }

  /** Renames an agent, only if it is still at the given version. */
  rename(
    tenantId: string,
    aiAgentId: string,
    name: string,
    etag: string,
  ): Observable<Versioned<AiAgent>> {
    return this.conditional('PUT', `${this.agentUrl(tenantId, aiAgentId)}/name`, etag, { name });
  }

  /** Replaces an agent's instructions, only if it is still at the given version. */
  updateInstructions(
    tenantId: string,
    aiAgentId: string,
    instructions: string,
    etag: string,
  ): Observable<Versioned<AiAgent>> {
    return this.conditional('PUT', `${this.agentUrl(tenantId, aiAgentId)}/instructions`, etag, {
      instructions,
    });
  }

  /** Activates an agent, only if it is still at the given version. */
  activate(tenantId: string, aiAgentId: string, etag: string): Observable<Versioned<AiAgent>> {
    return this.conditional('POST', `${this.agentUrl(tenantId, aiAgentId)}/activate`, etag, null);
  }

  /** Disables an agent, only if it is still at the given version. */
  disable(tenantId: string, aiAgentId: string, etag: string): Observable<Versioned<AiAgent>> {
    return this.conditional('POST', `${this.agentUrl(tenantId, aiAgentId)}/disable`, etag, null);
  }

  /**
   * Asks the agent to answer one message.
   *
   * Stateless and single-turn, because that is what the endpoint is. It sends no
   * precondition and returns no tag, so a preview can never advance the version
   * the editor is holding.
   */
  preview(tenantId: string, aiAgentId: string, message: string): Observable<AiAgentPreview> {
    return this.http.post<AiAgentPreview>(`${this.agentUrl(tenantId, aiAgentId)}/preview`, {
      message,
    });
  }

  /** Website conversation settings have their own tag, independent from agent instructions. */
  experience(tenantId: string, aiAgentId: string): Observable<Versioned<AgentExperienceRead>> {
    return this.http
      .get<AgentExperienceRead>(`${this.agentUrl(tenantId, aiAgentId)}/experience`, {
        observe: 'response',
      })
      .pipe(map(withEntityTag));
  }

  updateExperience(
    tenantId: string,
    aiAgentId: string,
    settings: ExperienceSettings,
    etag: string,
  ): Observable<Versioned<AgentExperienceRead>> {
    return this.http
      .put<AgentExperienceRead>(`${this.agentUrl(tenantId, aiAgentId)}/experience`, settings, {
        headers: { 'If-Match': etag },
        observe: 'response',
      })
      .pipe(map(withEntityTag));
  }

  /** Every agent mutation, with its precondition attached. */
  private conditional(
    method: 'PUT' | 'POST',
    url: string,
    etag: string,
    body: unknown,
  ): Observable<Versioned<AiAgent>> {
    return this.http
      .request<AiAgent>(method, url, {
        body,
        headers: { 'If-Match': etag },
        observe: 'response',
      })
      .pipe(map(withEntityTag));
  }

  private agentsUrl(tenantId: string): string {
    return `/api/tenants/${tenantId}/ai-agents`;
  }

  private agentUrl(tenantId: string, aiAgentId: string): string {
    return `${this.agentsUrl(tenantId)}/${aiAgentId}`;
  }
}
