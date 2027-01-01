import { accountPath, api } from '#lib/api/client.js';
import { destinationBody, type Destination, type WebhookDeliveryStatus } from './session-webhook.js';

export function webhookApi(owner: string) {
	const base = accountPath(owner, '/webhooks');
	const path = (id: string) => base + '/' + encodeURIComponent(id);
	return {
		list: () => api.get<Destination[]>(base),
		save(saved: Destination, draft: Destination) {
			const body = destinationBody(saved, draft);
			return saved.id ? api.put<Destination>(path(saved.id), body) : api.post<Destination>(base, body);
		},
		remove: (id: string) => api.delete(path(id)),
		test: (id: string) => api.post<WebhookDeliveryStatus>(path(id) + '/test')
	};
}
