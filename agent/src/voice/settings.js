'use strict';
const sessionKey = location.hash.slice(1);
history.replaceState(null, '', '/');
const $ = (id) => document.getElementById(id);
let original,
	profiles = [],
	current = 0,
	step = 0,
	busy = false,
	muted = false,
	secondaryNoiseFloor,
	noiseFloor;
const notify = (message, error = false) => {
	$('notice').textContent = message;
	$('notice').className = error ? 'error' : '';
};
async function send(action, data = {}) {
	const response = await fetch('/action', {
		method: 'POST',
		headers: { 'Content-Type': 'application/json', 'X-Voice-Session': sessionKey },
		body: JSON.stringify({ action, ...data }),
		credentials: 'omit',
		keepalive: action === 'close',
	});
	const body = await response.json();
	if (body.error) throw new Error(body.error);
	return body;
}
async function perform(work) {
	if (busy) return;
	busy = true;
	document.querySelector('main').inert = true;
	$('save').disabled = true;
	try {
		await work();
	} catch (e) {
		notify(e instanceof TypeError ? 'Session closed. Reopen Voice settings from the tray.' : e.message, true);
	} finally {
		busy = false;
		document.querySelector('main').inert = false;
		$('save').disabled = !original;
	}
}
function page(id) {
	document.querySelectorAll('main section').forEach((s) => (s.hidden = s.id !== id));
	document
		.querySelectorAll('nav button')
		.forEach((b) => b.setAttribute('aria-pressed', String(b.dataset.page === id)));
	window.scrollTo(0, 0);
}
document.querySelectorAll('nav button').forEach((b) => (b.onclick = () => page(b.dataset.page)));
function input(placeholder, value = '') {
	const el = document.createElement('input');
	el.placeholder = placeholder;
	el.setAttribute('aria-label', placeholder);
	el.value = value;
	el.spellcheck = false;
	return el;
}
function button(label, click) {
	const b = document.createElement('button');
	b.textContent = label;
	b.onclick = click;
	return b;
}
function row(parent, ...items) {
	const line = document.createElement('div');
	line.className = 'row';
	const del = button('Remove', () => line.remove());
	del.className = 'remove';
	line.append(...items, del);
	parent.append(line);
	return line;
}
function avatar(name, id) {
	row($('avatars'), input('Alias', name), input('Avatar ID · avtr_…', id));
}
function phrase(name, target) {
	row($('phrases'), input('What you say', name), input('Command · wear Ember', target));
}
function preset(name = '', id = '', values = []) {
	const group = document.createElement('div');
	group.className = 'sub';
	const title = row(group, input('Outfit name', name), input('Avatar ID · avtr_…', id));
	title.lastChild.onclick = () => group.remove();
	const controls = document.createElement('div');
	function parameter(key = '', kind = 'Toggle', value = 'true') {
		const type = document.createElement('select');
		type.setAttribute('aria-label', 'Parameter type');
		for (const t of ['Toggle', 'Integer', 'Float']) type.add(new Option(t, t));
		type.value = kind;
		const v = input('Value', value);
		type.onchange = () => (v.value = type.value === 'Toggle' ? 'true' : '0');
		row(controls, input('OSC parameter', key), type, v);
	}
	group.append(
		controls,
		button('+ Parameter', () => parameter()),
	);
	$('presets').append(group);
	if (values.length) values.forEach((v) => parameter(...v));
	else parameter();
}
function collect() {
	const pairs = (id) =>
		Array.from($(id).children, (r) => [r.children[0].value.trim(), r.children[1].value.trim()]);
	profiles[current] = {
		id: $('user').value.trim(),
		avatars: pairs('avatars'),
		phrases: pairs('phrases'),
		presets: Array.from($('presets').children, (p) => [
			p.firstChild.children[0].value.trim(),
			p.firstChild.children[1].value.trim(),
			Array.from(p.children[1].children, (r) =>
				Array.from(r.querySelectorAll('input,select'), (e) => e.value.trim()),
			),
		]),
	};
}
function render() {
	const p = profiles[current];
	$('account').replaceChildren(...profiles.map((v, i) => new Option(v.id || 'New account', String(i))));
	$('account').value = String(current);
	$('user').value = p.id;
	for (const k of ['avatars', 'presets', 'phrases']) $(k).replaceChildren();
	p.avatars.forEach((v) => avatar(...v));
	p.phrases.forEach((v) => phrase(...v));
	p.presets.forEach((v) => preset(...v));
}
const blank = () => ({ id: '', avatars: [], phrases: [], presets: [] });
$('account').onchange = () => {
	collect();
	current = Number($('account').value);
	render();
};
$('newAccount').onclick = () => {
	collect();
	profiles.push(blank());
	current = profiles.length - 1;
	render();
	$('user').focus();
};
$('deleteAccount').onclick = () => {
	if (confirm('Remove this account and its shortcuts from voice settings?')) {
		profiles.splice(current, 1);
		if (!profiles.length) profiles.push(blank());
		current = 0;
		render();
	}
};
$('addAvatar').onclick = () => avatar();
$('addPreset').onclick = () => preset();
$('addPhrase').onclick = () => phrase();
$('teach').onclick = () => page('actions');
function unique(entries, kind) {
	if (entries.some(([k]) => !k) || new Set(entries.map(([k]) => k)).size !== entries.length)
		throw new Error('Check missing or duplicate ' + kind + ' names.');
	return Object.fromEntries(entries);
}
function valueOfControl(type, v) {
	if (type === 'Toggle' && ['true', 'false'].includes(v)) return v === 'true';
	const n = Number(v);
	if (v && type === 'Integer' && Number.isInteger(n) && n >= 0 && n <= 255) return n;
	if (v && type === 'Float' && Number.isFinite(n) && n >= -1 && n <= 1) return { float: n };
	throw new Error('Use true or false, an integer from 0 to 255, or a float from −1 to 1.');
}
function options(save = false) {
	const o = {
		...original,
		worker: $('url').value.trim(),
		enabled: $('enabled').checked,
		allowAi: $('ai').checked,
		gameControl: $('gameControl').checked,
		serverProfiles: $('serverProfiles').checked,
		liveEditor: $('liveEditor').checked,
		localCommands: $('localCommands').checked,
		quickControls: $('quickControls').checked,
		discoverNames: $('discoverNames').checked,
		assistant: $('assistant').checked,
		conversation: $('conversation').checked,
		shareAvatar: $('shareAvatar').checked,
		continueListening: $('continueListening').checked,
		contextual: $('contextual').checked,
		heartVoice: $('heartVoice').checked,
		language: $('language').value.trim() || 'auto',
		hotkey: $('hotkey').value.trim(),
		capture: {
			...original.capture,
			microphone: $('mic').value,
			secondMicrophone: $('secondMic').value,
			inputMode: $('inputMode').value,
			secondaryNoiseFloor,
			wakeModel: $('word').value.trim() ? 'speech:' + $('word').value.trim() : $('wake').value.trim(),
			threshold: Number($('threshold').value),
			silenceMs: Number($('silence').value),
			chime: $('chime').checked,
			noiseFloor,
		},
	};
	if ($('token').value) o.token = $('token').value;
	if (save) {
		collect();
		try {
			const accounts = profiles.filter(
				(p) => p.id || p.avatars.length || p.presets.length || p.phrases.length,
			);
			if (!accounts.length && o.enabled) throw new Error('Enter your VRChat user ID under Commands.');
			o.accounts = unique(
				accounts.map((p) => [
					p.id,
					{
						avatars: unique(p.avatars, 'avatar'),
						phrases: unique(p.phrases, 'phrase'),
						presets: unique(
							p.presets.map(([name, id, controls]) => [
								name,
								{
									avatarId: id,
									values: unique(
										controls.map(([key, type, v]) => [key, valueOfControl(type, v)]),
										'parameter',
									),
								},
							]),
							'outfit',
						),
					},
				]),
				'account',
			);
		} catch (e) {
			page('actions');
			throw e;
		}
	}
	return o;
}
$('test').onclick = () =>
	perform(async () => {
		notify('Checking worker and token…');
		await send('test', { options: options() });
		notify('Connected · speech worker accepted the token.');
	});
$('browse').onclick = () =>
	perform(async () => {
		const r = await send('browse');
		if (r.path) {
			$('word').value = '';
			$('wake').value = r.path;
			reset();
		}
	});
function reset() {
	step = 0;
	$('result').textContent = '';
	$('prompt').textContent = 'Step 1 · Stay quiet for 3 seconds.';
	$('record').textContent = 'Record room noise';
	$('record').disabled = false;
}
$('reset').onclick = reset;
$('mic').onchange = $('secondMic').onchange = $('calibrateMic').onchange = reset;
$('wake').oninput = () => {
	$('word').value = '';
	reset();
};
$('word').oninput = () => {
	$('wake').value = '';
	reset();
};
$('record').onclick = () =>
	perform(async () => {
		if (!$('enabled').checked || muted) throw new Error('Enable voice and unmute the tray microphone first.');
		notify('Recording locally…');
		try {
			const opts = options();
			const second = $('calibrateMic').value === 'secondary';
			if (second) {
				if (!opts.capture.secondMicrophone) throw new Error('Select the second microphone first.');
				opts.capture.microphone = opts.capture.secondMicrophone;
				opts.capture.noiseFloor = secondaryNoiseFloor;
			}
			const r = await send('record', { options: opts, step });
			if (r.capture) {
				if (second) secondaryNoiseFloor = r.capture.noiseFloor;
				else noiseFloor = r.capture.noiseFloor;
				$('threshold').value = r.capture.threshold;
				$('silence').value = r.capture.silenceMs;
				$('replace').checked = true;
				$('record').disabled = true;
				$('prompt').textContent = 'Calibration complete';
				$('result').textContent =
					'Noise floor ' +
					r.capture.noiseFloor.toFixed(1) +
					' · Silence ' +
					r.capture.silenceMs +
					' ms' +
					(r.capture.wakeModel ? ' · Threshold ' + r.capture.threshold.toFixed(2) : '');
				notify('Save to apply the measurements.');
			} else {
				step = r.step;
				const wake = step > 3;
				$('record').textContent = wake ? 'Record wake word' : 'Record command';
				$('prompt').textContent =
					'Step ' +
					(step + 1) +
					' · Say ' +
					(wake ? 'only your wake word' : 'a typical command') +
					' once in 4 seconds. Sample ' +
					(wake ? step - 3 : step) +
					' of 3.';
				notify('Sample captured. Microphone released.');
			}
		} catch (e) {
			reset();
			throw e;
		}
	});
function finish(message) {
	original = null;
	document.querySelector('main').textContent = message;
	document.querySelector('nav').hidden = true;
	document.querySelector('footer').hidden = true;
	$('state').textContent = 'Done';
}
$('save').onclick = () =>
	perform(async () => {
		const o = options(true);
		if (
			o.capture.inputMode !== 'manual' &&
			(!o.capture.secondMicrophone || o.capture.microphone === o.capture.secondMicrophone)
		)
			throw new Error('Choose a different second microphone.');
		if (
			o.enabled &&
			(!original.enabled ||
				o.gameControl !== !!original.gameControl ||
				o.liveEditor !== !!original.liveEditor ||
				o.localCommands !== !!original.localCommands ||
				o.quickControls !== !!original.quickControls ||
				o.discoverNames !== !!original.discoverNames ||
				o.assistant !== !!original.assistant ||
				o.conversation !== !!original.conversation ||
				o.shareAvatar !== !!original.shareAvatar ||
				o.continueListening !== !!original.continueListening ||
				o.contextual !== !!original.contextual ||
				o.heartVoice !== !!original.heartVoice ||
				o.capture.inputMode !== (original.capture?.inputMode || 'manual') ||
				o.capture.secondMicrophone !== (original.capture?.secondMicrophone || '') ||
				o.worker !== original.worker ||
				o.capture.wakeModel !== (original.capture?.wakeModel || '')) &&
			!confirm(
				'Enable voice on this PC? ' +
					(o.capture.wakeModel
						? o.gameControl
							? 'Wake listening stays on while connected, including outside VRChat. '
							: 'The wake word listens locally while connected to a running game. '
						: '') +
					(o.continueListening ? 'Up to three follow-up clips may be sent without a new wake word. ' : '') +
					(o.liveEditor ? 'Authenticated VRCXD clients can view and operate avatar controls. Connected assistants can read them. ' : '') +
					(o.shareAvatar ? 'Contextual turns may share the current avatar name and toggle labels. ' : '') +
					'A trigger sends audio and phrases to ' +
					o.worker +
					'.',
			)
		)
			return;
		await send('save', { options: o, replaceCalibration: $('replace').checked });
		$('token').value = '';
		finish('Saved. The agent is restarting. You can close this window.');
	});
$('cancel').onclick = async () => {
	if (busy) return;
	try {
		await send('close');
	} finally {
		finish('No changes saved. You can close this window.');
		window.close();
	}
};
window.addEventListener('pagehide', () => {
	if (original) send('close').catch(() => {});
});
function showState() {
	$('state').textContent = !$('enabled').checked ? 'Voice off' : muted ? 'Muted in tray' : 'Voice enabled';
}
$('enabled').onchange = showState;
perform(async () => {
	const result = await send('load'),
		o = result.options,
		c = o.capture || {};
	muted = result.muted;
	$('enabled').checked = !!o.enabled;
	$('ai').checked = !!o.allowAi;
	$('gameControl').checked = !!o.gameControl;
	$('serverProfiles').checked = !!o.serverProfiles;
	$('liveEditor').checked = !!o.liveEditor;
	$('localCommands').checked = !!o.localCommands;
	$('quickControls').checked = !!o.quickControls;
	$('discoverNames').checked = !!o.discoverNames;
	$('assistant').checked = !!o.assistant;
	$('conversation').checked = !!o.conversation;
	$('shareAvatar').checked = !!o.shareAvatar;
	$('continueListening').checked = !!o.continueListening;
	$('contextual').checked = !!o.contextual;
	$('heartVoice').checked = !!o.heartVoice;
	$('inputMode').value = c.inputMode || 'manual';
	for (const m of new Set([...result.microphones, c.secondMicrophone].filter(Boolean)))
		$('secondMic').add(new Option(m, m));
	$('secondMic').value = c.secondMicrophone || '';
	secondaryNoiseFloor = c.secondaryNoiseFloor || 60;
	$('url').value = o.worker || '';
	$('language').value = o.language || 'auto';
	$('hotkey').value = o.hotkey ?? 'Ctrl+Shift+F8';
	if (result.hasToken) $('token').placeholder = 'Saved · leave blank to keep';
	for (const m of new Set([...result.microphones, c.microphone].filter(Boolean))) $('mic').add(new Option(m, m));
	$('mic').value = c.microphone || '';
	if (c.wakeModel?.startsWith('speech:')) $('word').value = c.wakeModel.slice(7);
	else $('wake').value = c.wakeModel || '';
	$('threshold').value = c.threshold ?? 0.5;
	$('chime').checked = c.chime ?? true;
	$('silence').value = c.silenceMs ?? 800;
	noiseFloor = c.noiseFloor;
	$('trained').hidden = !result.trained;
	profiles = Object.entries(o.accounts).map(([id, p]) => ({
		id,
		avatars: Object.entries(p.avatars || {}),
		phrases: Object.entries(p.phrases || {}),
		presets: Object.entries(p.presets || {}).map(([name, v]) => [
			name,
			v.avatarId,
			Object.entries(v.values).map(([k, n]) => [
				k,
				typeof n === 'boolean' ? 'Toggle' : typeof n === 'object' ? 'Float' : 'Integer',
				String(n?.float ?? n),
			]),
		]),
	}));
	if (!profiles.length) profiles.push(blank());
	render();
	reset();
	showState();
	original = o;
	notify(result.trained ? 'Saved calibration overrides manual values.' : 'Settings stay on this PC.');
});
