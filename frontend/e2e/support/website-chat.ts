import { APIRequestContext } from '@playwright/test';
import { post } from './api';

/** An active agent with an active website chat of its own; returns the chat's public key. */
export async function agentWithChat(
  api: APIRequestContext,
  base: string,
  name: string,
): Promise<string> {
  const agent = await post(api, `${base}/ai-agents`, {
    name,
    instructions: 'Answer the visitor briefly.',
  });
  const agentId = (await agent.json()).id;

  await post(
    api,
    `${base}/ai-agents/${agentId}/activate`,
    {},
    { 'If-Match': agent.headers()['etag'] },
  );

  const chat = await post(api, `${base}/website-chat`, { aiAgentId: agentId });
  const created = await chat.json();

  await post(
    api,
    `${base}/website-chat/${created.id}/activate`,
    {},
    { 'If-Match': chat.headers()['etag'] },
  );

  return publicKey(api, base, created.id);
}

async function publicKey(
  api: APIRequestContext,
  base: string,
  endpointId: string,
): Promise<string> {
  const listed = await (await api.get(`${base}/website-chat`)).json();
  const endpoints: { id: string; publicKey: string }[] = listed.items ?? listed;
  const key = endpoints.find((endpoint) => endpoint.id === endpointId)?.publicKey;

  if (!key) {
    throw new Error('The website chat has no public key.');
  }

  return key;
}
