// The original draws its navigation, tools and dashboard icons with the Remix Icon font, and a
// custom folder or dashboard stores the class name of one (`ri-rss-line`). The ones the app itself
// uses are drawn here with lucide, as the rest of the client is, so the font's 150 KB of CSS is not
// loaded for them; any other stored or pasted name still works, through the font, loaded on first use.
import type { Component } from 'svelte';
import Activity from '@lucide/svelte/icons/activity';
import Archive from '@lucide/svelte/icons/archive';
import ArrowUpLeft from '@lucide/svelte/icons/arrow-up-left';
import Ban from '@lucide/svelte/icons/ban';
import Bell from '@lucide/svelte/icons/bell';
import BookUser from '@lucide/svelte/icons/book-user';
import CalendarDays from '@lucide/svelte/icons/calendar-days';
import Camera from '@lucide/svelte/icons/camera';
import ChartBar from '@lucide/svelte/icons/chart-bar';
import ChartPie from '@lucide/svelte/icons/chart-pie';
import ChevronDown from '@lucide/svelte/icons/chevron-down';
import CircleQuestionMark from '@lucide/svelte/icons/circle-question-mark';
import ClipboardList from '@lucide/svelte/icons/clipboard-list';
import Compass from '@lucide/svelte/icons/compass';
import Contact from '@lucide/svelte/icons/contact';
import Drama from '@lucide/svelte/icons/drama';
import Flag from '@lucide/svelte/icons/flag';
import Flame from '@lucide/svelte/icons/flame';
import Folder from '@lucide/svelte/icons/folder';
import FolderCog from '@lucide/svelte/icons/folder-cog';
import FolderX from '@lucide/svelte/icons/folder-x';
import Gamepad2 from '@lucide/svelte/icons/gamepad-2';
import Globe from '@lucide/svelte/icons/globe';
import HandHeart from '@lucide/svelte/icons/hand-heart';
import HeartHandshake from '@lucide/svelte/icons/heart-handshake';
import Image from '@lucide/svelte/icons/image';
import Images from '@lucide/svelte/icons/images';
import LayoutDashboard from '@lucide/svelte/icons/layout-dashboard';
import LayoutGrid from '@lucide/svelte/icons/layout-grid';
import ListMusic from '@lucide/svelte/icons/list-music';
import Mail from '@lucide/svelte/icons/mail';
import MapPinned from '@lucide/svelte/icons/map-pinned';
import Megaphone from '@lucide/svelte/icons/megaphone';
import MessagesSquare from '@lucide/svelte/icons/messages-square';
import Minus from '@lucide/svelte/icons/minus';
import MonitorPlay from '@lucide/svelte/icons/monitor-play';
import NotebookText from '@lucide/svelte/icons/notebook-text';
import Orbit from '@lucide/svelte/icons/orbit';
import PanelLeft from '@lucide/svelte/icons/panel-left';
import PanelLeftClose from '@lucide/svelte/icons/panel-left-close';
import PenLine from '@lucide/svelte/icons/pen-line';
import Play from '@lucide/svelte/icons/play';
import Plus from '@lucide/svelte/icons/plus';
import RotateCcwClock from '@lucide/svelte/icons/rotate-ccw-clock';
import Rss from '@lucide/svelte/icons/rss';
import Sailboat from '@lucide/svelte/icons/sailboat';
import Search from '@lucide/svelte/icons/search';
import Settings from '@lucide/svelte/icons/settings';
import ShieldUser from '@lucide/svelte/icons/shield-user';
import ShoppingBag from '@lucide/svelte/icons/shopping-bag';
import SquareTerminal from '@lucide/svelte/icons/square-terminal';
import Star from '@lucide/svelte/icons/star';
import Store from '@lucide/svelte/icons/store';
import Tag from '@lucide/svelte/icons/tag';
import UserCog from '@lucide/svelte/icons/user-cog';
import UserRound from '@lucide/svelte/icons/user-round';
import Users from '@lucide/svelte/icons/users';
import UsersRound from '@lucide/svelte/icons/users-round';
import Video from '@lucide/svelte/icons/video';
import Wine from '@lucide/svelte/icons/wine';
import Wrench from '@lucide/svelte/icons/wrench';

export const LUCIDE_FOR_REMIX: Record<string, Component> = {
	'ri-add-line': Plus,
	'ri-apps-2-line': LayoutGrid,
	'ri-archive-stack-line': Archive,
	'ri-arrow-down-s-line': ChevronDown,
	'ri-arrow-left-up-line': ArrowUpLeft,
	'ri-bar-chart-horizontal-line': ChartBar,
	'ri-booklet-line': NotebookText,
	'ri-calendar-event-line': CalendarDays,
	'ri-camera-line': Camera,
	'ri-compass-3-line': Compass,
	'ri-contacts-book-3-line': BookUser,
	'ri-contacts-line': Contact,
	'ri-dashboard-line': LayoutDashboard,
	'ri-discord-line': MessagesSquare,
	'ri-earth-line': Globe,
	'ri-emotion-line': Drama,
	'ri-empathize-line': HandHeart,
	'ri-file-list-3-line': ClipboardList,
	'ri-fire-line': Flame,
	'ri-flag-line': Flag,
	'ri-folder-image-line': Images,
	'ri-folder-line': Folder,
	'ri-folder-settings-line': FolderCog,
	'ri-folder-warning-line': FolderX,
	'ri-forbid-line': Ban,
	'ri-gamepad-line': Gamepad2,
	'ri-goblet-line': Wine,
	'ri-group-2-line': UsersRound,
	'ri-group-3-line': Users,
	'ri-group-line': Users,
	'ri-history-line': RotateCcwClock,
	'ri-image-line': Image,
	'ri-mail-line': Mail,
	'ri-megaphone-line': Megaphone,
	'ri-menu-fold-line': PanelLeftClose,
	'ri-music-2-line': ListMusic,
	'ri-notification-2-line': Bell,
	'ri-pie-chart-line': ChartPie,
	'ri-planet-line': Orbit,
	'ri-play-fill': Play,
	'ri-price-tag-3-line': Tag,
	'ri-pulse-line': Activity,
	'ri-question-line': CircleQuestionMark,
	'ri-quill-pen-line': PenLine,
	'ri-rss-line': Rss,
	'ri-sailboat-line': Sailboat,
	'ri-search-line': Search,
	'ri-settings-3-line': Settings,
	'ri-shield-user-line': ShieldUser,
	'ri-shopping-bag-line': ShoppingBag,
	'ri-side-bar-line': PanelLeft,
	'ri-star-line': Star,
	'ri-store-2-line': Store,
	'ri-subtract-line': Minus,
	'ri-terminal-box-line': SquareTerminal,
	'ri-tools-line': Wrench,
	'ri-user-3-line': UserRound,
	'ri-user-heart-line': HeartHandshake,
	'ri-user-location-line': MapPinned,
	'ri-user-settings-line': UserCog,
	'ri-vidicon-line': Video,
	'ri-youtube-fill': MonitorPlay
};

let remixicon: Promise<unknown> | undefined;

/** Loads the Remix Icon stylesheet once, for a name the table above does not draw. */
export function ensureRemixicon(): Promise<unknown> {
	return (remixicon ??= import('remixicon/fonts/remixicon.css'));
}
