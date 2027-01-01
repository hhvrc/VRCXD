import { describe, expect, test } from 'vitest';
import { vrOverlayChoice } from '../settings/vr-overlay-choice.js';

describe('the VR notification switches by operating system', () => {
	test('upstream #1635 Linux gets the WayVR switch and no OVR Toolkit', () => {
		expect(vrOverlayChoice('linux')).toEqual({ xsOverlayWayVr: true, ovrToolkit: false });
	});

	test('upstream #1635 Windows, and a PC not known yet, keep XSOverlay and OVR Toolkit', () => {
		expect(vrOverlayChoice('windows')).toEqual({ xsOverlayWayVr: false, ovrToolkit: true });
		expect(vrOverlayChoice(null)).toEqual({ xsOverlayWayVr: false, ovrToolkit: true });
	});
});
