import { ApiError } from '#lib/api/client.js';
import { toast } from 'svelte-sonner';
import { Setting } from '#lib/settings/setting.svelte.js';
import { DEFAULT_CHAT_ENDPOINT, translateChat, translateGoogle, type TranslationApiType } from '#lib/settings/translation-api.js';

// The original's Bio Translation API settings (stores/settings/advanced.js): Google Translate with
// an API key, or a chat completions endpoint. The original calls them from its native side; here
// the browser does (translation-api.ts). The settings stay in this browser, as the original keeps
// them in its local config.

export const BIO_LANGUAGES: { code: string; name: string }[] = [
	{ code: 'cs', name: 'Čeština (cs)' },
	{ code: 'en', name: 'English (en)' },
	{ code: 'es', name: 'Español (es)' },
	{ code: 'fr', name: 'Français (fr)' },
	{ code: 'hu', name: 'Magyar (hu)' },
	{ code: 'ja', name: '日本語 (ja)' },
	{ code: 'ko', name: '한국어 (ko)' },
	{ code: 'pl', name: 'Polski (pl)' },
	{ code: 'pt', name: 'Português Brasileiro (pt-br)' },
	{ code: 'ru', name: 'Русский (ru)' },
	{ code: 'th', name: 'ภาษาไทย (th)' },
	{ code: 'vi', name: 'Tiếng Việt (vi)' },
	{ code: 'zh-CN', name: '简体中文 (zh-CN)' },
	{ code: 'zh-TW', name: '繁體中文 (zh-TW)' }
];

const text = (key: string) => new Setting(key, '', (value) => (typeof value === 'string' ? value : ''));

export type TranslationApiConfig = { type: TranslationApiType; key: string; endpoint: string; model: string; prompt: string };

class Translation {
	enabled = new Setting('VRCX_translationAPI', false);
	bioLanguage = new Setting('VRCX_bioLanguage', 'en', (value) => (BIO_LANGUAGES.some((l) => l.code === value) ? (value as string) : 'en'));
	#type = new Setting<TranslationApiType>('VRCX_translationAPIType', 'google', (value) => (value === 'openai' ? 'openai' : 'google'));
	#key = text('VRCX_translationAPIKey');
	#endpoint = text('VRCX_translationAPIEndpoint');
	#model = text('VRCX_translationAPIModel');
	#prompt = text('VRCX_translationAPIPrompt');

	get config(): TranslationApiConfig {
		return { type: this.#type.value, key: this.#key.value, endpoint: this.#endpoint.value, model: this.#model.value, prompt: this.#prompt.value };
	}

	/** saveTranslationApiConfig: every field, as the dialog has them. */
	saveConfig(config: TranslationApiConfig) {
		this.#type.value = config.type;
		this.#key.value = config.key;
		this.#endpoint.value = config.endpoint;
		this.#model.value = config.model;
		this.#prompt.value = config.prompt;
	}

	get providerLabel() {
		return this.#type.value === 'openai' ? 'OpenAI' : 'Google';
	}

	/** translateText: null, with a toast saying why, when it can't. `overrides` is the dialog's unsaved form, for its Test. */
	async translate(text: string, target: string, overrides?: TranslationApiConfig): Promise<string | null> {
		if (!this.enabled.value) {
			toast.warning('Translation API disabled');
			return null;
		}
		const config = overrides ?? this.config;
		if (config.type === 'google') {
			if (!config.key) {
				toast.warning('No Translation API key configured');
				return null;
			}
			try {
				return await translateGoogle(text, target, config.key);
			} catch (err) {
				toast.error(`Translation failed: ${ApiError.from(err).message}`);
				return null;
			}
		}
		// The original's fallbacks, for settings saved before the dialog required both.
		const endpoint = config.endpoint || DEFAULT_CHAT_ENDPOINT;
		const model = config.model || 'gpt-5.1';
		try {
			return await translateChat(text, target, { endpoint, model, prompt: config.prompt, key: config.key });
		} catch (err) {
			console.error('[TranslationAPI]', err);
			toast.error('Translation failed');
			return null;
		}
	}
}

export const translation = new Translation();
