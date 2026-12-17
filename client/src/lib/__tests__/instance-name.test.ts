import { describe, expect, test } from 'vitest';
import { instanceNameView, isInstanceCreator, locationFullText, translateAccessType } from '../instances/instance-name.js';
import { parseLocation } from '../instances/location.js';

// The original's InstanceName, InstanceUserList and Location.vue's fullText (upstream c81158dc).
const view = (tag: string, options: Parameters<typeof instanceNameView>[1] = {}) => instanceNameView(parseLocation(tag), options);

describe('an instance name', () => {
	test('upstream #394 the explicit US West region has a flag and a label', () => {
		expect(view('wrld_1:1~region(usw)')).toMatchObject({ region: 'usw', regionTitle: 'US West' });
	});

	test('the name and the access type are separate: "#name" and a badge', () => {
		const v = view('wrld_1:12345~hidden(usr_other)~region(eu)');
		expect(v).toMatchObject({ name: '12345', title: '#12345', access: 'Friends+', region: 'eu', regionTitle: 'Europe' });
		expect(v.title).not.toContain('Friends+');
	});

	test("VRChat's display name for the instance replaces the name in the tag", () => {
		expect(view('wrld_1:12345', { displayName: 'Movie Night' })).toMatchObject({ name: 'Movie Night', title: '#Movie Night' });
		expect(view('wrld_1:12345', { displayName: '' }).name).toBe('12345');
		expect(view('wrld_1:12345', { displayName: null }).name).toBe('12345');
	});

	test('every access type has its name, group kinds with Group before them', () => {
		expect(view('wrld_1:1').access).toBe('Public');
		expect(view('wrld_1:1~friends(usr_1)').access).toBe('Friends');
		expect(view('wrld_1:1~private(usr_1)').access).toBe('Invite');
		expect(view('wrld_1:1~private(usr_1)~canRequestInvite').access).toBe('Invite+');
		expect(view('wrld_1:1~group(grp_1)').access).toBe('Group');
		expect(view('wrld_1:1~group(grp_1)~groupAccessType(public)').access).toBe('Group Public');
		expect(view('wrld_1:1~group(grp_1)~groupAccessType(plus)').access).toBe('Group Plus');
		expect(translateAccessType('groupMembers')).toBe('Members');
		expect(translateAccessType('somethingNew')).toBe('somethingNew');
	});

	test('an instance with no region in its tag is US West', () => {
		expect(view('wrld_1:1')).toMatchObject({ region: 'us', regionTitle: 'US West' });
	});

	test('the strict lock is for strict instances only', () => {
		expect(view('wrld_1:1~friends(usr_1)~strict').strict).toBe(true);
		expect(view('wrld_1:1~friends(usr_1)').strict).toBe(false);
	});

	test("the account's own instance reads as unlocked", () => {
		expect(view('wrld_1:1~private(usr_me)', { currentUserId: 'usr_me' }).unlocked).toBe(true);
		expect(view('wrld_1:1~private(usr_other)', { currentUserId: 'usr_me' }).unlocked).toBe(false);
	});

	test('a public instance is nobody\'s own, signed in or not', () => {
		expect(view('wrld_1:1', { currentUserId: 'usr_me' }).unlocked).toBe(false);
		expect(view('wrld_1:1', { currentUserId: '' }).unlocked).toBe(false);
		expect(view('wrld_1:1').unlocked).toBe(false);
	});

	test('the instance whose short name the world page was opened with is unlocked too', () => {
		expect(view('wrld_1:1~private(usr_other)', { shortName: 'abcd1234', worldDialogShortName: 'abcd1234' }).unlocked).toBe(true);
		expect(view('wrld_1:1~private(usr_other)', { shortName: 'abcd1234', worldDialogShortName: 'zzzz9999' }).unlocked).toBe(false);
		expect(view('wrld_1:1~private(usr_other)&shortName=abcd1234', { worldDialogShortName: 'abcd1234' }).unlocked).toBe(true);
	});

	test('two missing short names are not a match', () => {
		expect(view('wrld_1:1~private(usr_other)', { shortName: '', worldDialogShortName: '' }).unlocked).toBe(false);
		expect(view('wrld_1:1~private(usr_other)', { shortName: null, worldDialogShortName: null }).unlocked).toBe(false);
	});
});

describe("a location's full text", () => {
	test('the text alone when there is nothing else to say', () => {
		expect(locationFullText('Great World · Public', '12345', false, '')).toBe('Great World · Public');
	});

	test('the instance id only while Show Instance ID is on', () => {
		expect(locationFullText('Great World · Public', '12345', true, '')).toBe('Great World · Public · #12345');
		expect(locationFullText('Great World', '', true, '')).toBe('Great World');
	});

	test('the group in parentheses, after the instance id', () => {
		expect(locationFullText('Great World · Group', '12345', false, 'My Group')).toBe('Great World · Group (My Group)');
		expect(locationFullText('Great World · Group', '12345', true, 'My Group')).toBe('Great World · Group · #12345 (My Group)');
	});
});

describe('the crown in a user list', () => {
	test('only the creator wears it', () => {
		expect(isInstanceCreator('usr_a', 'usr_a')).toBe(true);
		expect(isInstanceCreator('usr_b', 'usr_a')).toBe(false);
	});

	test('nobody does in an instance without a creator', () => {
		expect(isInstanceCreator('usr_a', '')).toBe(false);
		expect(isInstanceCreator('usr_a', null)).toBe(false);
		expect(isInstanceCreator('usr_a', undefined)).toBe(false);
		expect(isInstanceCreator('', '')).toBe(false);
	});
});
