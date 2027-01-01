import { afterEach, describe, expect, test, vi } from 'vitest';
import { defaultPrompt, fetchModels, modelIds, modelsUrl, translateChat } from '#lib/settings/translation-api.js';

afterEach(() => vi.unstubAllGlobals());

const answer = (status: number, body: unknown) => ({ status, json: async () => body, text: async () => JSON.stringify(body) }) as Response;

describe('modelsUrl', () => {
	test('swaps chat/completions for models', () => {
		expect(modelsUrl('https://api.openai.com/v1/chat/completions')).toBe('https://api.openai.com/v1/models');
		expect(modelsUrl('http://localhost:11434/v1/chat/completions/?a=1#b')).toBe('http://localhost:11434/v1/models');
	});
	test('keeps a models url and appends to a base', () => {
		expect(modelsUrl('https://host/v1/models/')).toBe('https://host/v1/models');
		expect(modelsUrl('https://host/v1')).toBe('https://host/v1/models');
	});
	test('handles text that is not a url', () => {
		expect(modelsUrl('host/v1/chat/completions')).toBe('host/v1/models');
		expect(modelsUrl('host/v1/')).toBe('host/v1/models');
	});
});

describe('modelIds', () => {
	test('sorted string ids only', () => {
		expect(modelIds({ data: [{ id: 'b' }, { id: '' }, { id: 3 }, null, { id: 'a' }] })).toEqual(['a', 'b']);
	});
	test('nothing without a list', () => {
		expect(modelIds({ models: [] })).toEqual([]);
		expect(modelIds(null)).toEqual([]);
	});
});

describe('upstream #1625 fetchModels', () => {
	test('asks the models url with the key', async () => {
		const fetchMock = vi.fn(async () => answer(200, { data: [{ id: 'm1' }] }));
		vi.stubGlobal('fetch', fetchMock);
		expect(await fetchModels('https://host/v1/chat/completions', 'sk')).toEqual(['m1']);
		expect(fetchMock).toHaveBeenCalledWith('https://host/v1/models', { headers: { Authorization: 'Bearer sk' } });
	});
	test('sends no Authorization without a key and throws on an error status', async () => {
		const fetchMock = vi.fn(async () => answer(401, 'no'));
		vi.stubGlobal('fetch', fetchMock);
		await expect(fetchModels('https://host/v1', '')).rejects.toThrow('Failed to fetch models: 401');
		expect(fetchMock).toHaveBeenCalledWith('https://host/v1/models', { headers: {} });
	});
});

// Bio translation offered one provider; a chat completions endpoint can be set as well.
describe('upstream #1522 translateChat', () => {
	const config = { endpoint: 'https://host/v1/chat/completions', model: 'm', prompt: '', key: '' };

	test('sends the default prompt and trims the answer', async () => {
		const fetchMock = vi.fn(async (_url: string, _init: RequestInit) => answer(200, { choices: [{ message: { content: ' Bonjour \n' } }] }));
		vi.stubGlobal('fetch', fetchMock);
		expect(await translateChat('Hello', 'fr', config)).toBe('Bonjour');
		const [url, init] = fetchMock.mock.calls[0];
		expect(url).toBe(config.endpoint);
		expect(init.headers).toEqual({ 'Content-Type': 'application/json', 'HTTP-Referer': 'https://vrcx.app', 'X-Title': 'VRCX' });
		expect(JSON.parse(init.body as string)).toEqual({
			model: 'm',
			messages: [
				{ role: 'system', content: defaultPrompt('fr') },
				{ role: 'user', content: 'Hello' }
			]
		});
	});
	test('uses the custom prompt and the key', async () => {
		const fetchMock = vi.fn(async (_url: string, _init: RequestInit) => answer(200, { choices: [{ message: { content: 'x' } }] }));
		vi.stubGlobal('fetch', fetchMock);
		await translateChat('Hello', 'fr', { ...config, prompt: 'Be brief', key: 'sk' });
		const init = fetchMock.mock.calls[0][1];
		expect((init.headers as Record<string, string>).Authorization).toBe('Bearer sk');
		expect(JSON.parse(init.body as string).messages[0].content).toBe('Be brief');
	});
	test('null when there is no text, throws on an error status', async () => {
		vi.stubGlobal('fetch', vi.fn(async () => answer(200, { choices: [] })));
		expect(await translateChat('Hello', 'fr', config)).toBeNull();
		vi.stubGlobal('fetch', vi.fn(async () => answer(500, 'boom')));
		await expect(translateChat('Hello', 'fr', config)).rejects.toThrow('Translation API error: 500');
	});
});

// Gateways tell which app sent a request by HTTP-Referer, not Referer.
describe('upstream #1622 #1623 the translation request names its app', () => {
	test('by HTTP-Referer and X-Title', async () => {
		const fetchMock = vi.fn(async (_url: string, _init: RequestInit) => answer(200, { choices: [{ message: { content: 'x' } }] }));
		vi.stubGlobal('fetch', fetchMock);
		await translateChat('Hello', 'fr', { endpoint: 'https://host/v1/chat/completions', model: 'm', prompt: '', key: 'sk' });
		const headers = fetchMock.mock.calls[0][1].headers as Record<string, string>;
		expect(headers['HTTP-Referer']).toBe('https://vrcx.app');
		expect(headers['X-Title']).toBe('VRCX');
	});

	// A browser asks first whether the endpoint takes a header, unlike the original's native request.
	test('leaves them out for an endpoint whose preflight refuses them, and remembers it', async () => {
		const config = { endpoint: 'https://refuses.example/v1/chat/completions', model: 'm', prompt: '', key: 'sk' };
		const fetchMock = vi.fn(async (_url: string, init: RequestInit) => {
			if ('X-Title' in (init.headers as Record<string, string>)) throw new TypeError('Failed to fetch');
			return answer(200, { choices: [{ message: { content: 'x' } }] });
		});
		vi.stubGlobal('fetch', fetchMock);
		expect(await translateChat('Hello', 'fr', config)).toBe('x');
		expect(fetchMock).toHaveBeenCalledTimes(2);
		expect(fetchMock.mock.calls[1][1].headers).toEqual({ 'Content-Type': 'application/json', Authorization: 'Bearer sk' });
		await translateChat('Hello', 'fr', config);
		expect(fetchMock).toHaveBeenCalledTimes(3);
	});

	test('keeps sending them to an endpoint that was only unreachable', async () => {
		const config = { endpoint: 'https://down.example/v1/chat/completions', model: 'm', prompt: '', key: '' };
		const down = vi.fn(async (_url: string, _init: RequestInit): Promise<Response> => {
			throw new TypeError('Failed to fetch');
		});
		vi.stubGlobal('fetch', down);
		await expect(translateChat('Hello', 'fr', config)).rejects.toThrow('Failed to fetch');
		const up = vi.fn(async (_url: string, _init: RequestInit) => answer(200, { choices: [] }));
		vi.stubGlobal('fetch', up);
		await translateChat('Hello', 'fr', config);
		expect((up.mock.calls[0][1].headers as Record<string, string>)['X-Title']).toBe('VRCX');
	});
});
