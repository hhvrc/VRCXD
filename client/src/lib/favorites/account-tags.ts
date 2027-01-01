import { api } from '#lib/api/client.js';
import { mergeTags, readTags } from './custom-tags.js';

export class AccountTags {
	private pending?: Map<string, string[]>;

	async load(base: string, type: string, key: string) {
		const edits = (this.pending = new Map<string, string[]>());
		try {
			const rows = await api.get<Record<string, string[]>>(`${base}/tags`, { type });
			if (this.pending === edits) return mergeTags(readTags(key), rows, edits);
		} catch (error) {
			if (this.pending === edits) throw error;
		} finally {
			if (this.pending === edits) this.pending = undefined;
		}
	}

	cancel() {
		this.pending = undefined;
	}

	save(base: string, type: string, targetId: string, tags: string[]) {
		return api.put(`${base}/tags`, { type, targetId, tags });
	}

	saved(current: Map<string, string[]>, id: string, tags: string[]) {
		this.pending?.set(id, tags);
		return mergeTags(current, {}, new Map([[id, tags]]));
	}
}
