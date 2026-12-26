# Desktop and web parity review, 26 December 2026

## Scope

The reference is the bundled VRCX source under `legacy/src`. Chromium used
the local test host with synthetic data and external requests blocked. The
layout pass captured 28 signed-in routes at 1024 × 768 and 1280 × 800 and
opened all eight Settings tabs at both widths. It measured page overflow
and script errors. Some captures show loading or empty states. The browser
suite exercises interactions separately.

| VRCX area | VRCXD surfaces checked | Findings |
| --- | --- | --- |
| Layout, Sidebar and Dashboard | Sidebar, Feed navigation, dashboard, custom navigation menu and folder dialog | The search field displaced all three sidebar actions in a narrow pane even with no document overflow. The controls now wrap and shortcut hints yield space. The navigation menu, dialog and density labels now use translations. |
| Feed, Friend Log, Game Log and Notifications | Four log pages, filters, sessions and dashboard panels | Session updates now share the Game Log subscription. The history endpoint still supplies older pages and reconnect recovery. |
| Friend List, Friends Locations, Player List, Moderation, Search and Explore Instances | Six list and map views, user, world, group and avatar details | The friends pane is intentionally absent on Friend List and charts. The suite exercises detail pop-ups, action menus and dialog stacking. |
| Favorites and My Avatars | Friends, worlds, avatars and owned avatars | Grid and table actions, bulk selection and world context menus have browser coverage. |
| Charts | Activity, hot worlds, instances and mutual friends | Checked the layout with the test account. Sparse charts give limited evidence about dense legends and labels. |
| Settings | System, Interface, Social, Notifications, VR, Media, Integrations and Advanced | Tab switching worked at both widths. Long translations, notification controls and import review have separate browser checks. |
| Tools | Tools, Gallery, VRChat Store and Screenshot Metadata | PC Photos adds read-only access to the assigned computer. The browser folder picker remains available. Search requests metadata separately from image data. |

The layout checks found no document-level horizontal overflow. That metric
missed the clipped sidebar buttons, so a regression test checks the visible
area of each control. A Japanese browser test opens the navigation context
menu and checks the folder action in the dialog.

## Remaining verification

This is a source and browser review. It does not establish pixel equivalence
with a running upstream desktop build. Login, the launch redirect, every
nested menu and modal state, populated charts at high density, and an actual
VR overlay still need side-by-side review. The PC Photos browser fixture
simulates agent replies. Agent file access and server routing have separate
tests. A real photo library over the LAN remains a deployment check.
