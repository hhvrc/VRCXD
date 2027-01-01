---
kind: added
---
Search, sort and reset the order of your groups in edit mode, and group them by visibility

## Release Note
Groups tab: search and sort in edit mode, group by visibility
The Groups tab's search and sort now work in edit mode too, which opens in the in-game order. Reset Order saves the shown sort as your in-game order, a new Visibility sort lists Everyone, Friends and Hidden groups in turn, and on your own page "Group by visibility" splits your groups into those three sections.
- Upstream #1976, closing upstream #1969 and #1310.
- The move arrows show only in the in-game order with no search; Select All and the bulk actions act on the groups shown, and a new search clears the selection.
- In-Game Order and Visibility are for your own page only; another user's page falls back to Alphabetical. In-Game Order and Reset Order need the agent, which reaches VRChat's registry.
