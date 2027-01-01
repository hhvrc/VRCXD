---
kind: added
---
Add the Explore Instances page

## Release Note
Explore Instances
A new page, also available as a dashboard panel, shows VRChat's discover shelves as tabs: the instances VRChat suggests, with the friends who are in each, and its event shelves. Refresh reads a shelf again and Load more reads its next page.
- Upstream 0ab47294. Opening the page asks VRChat for the shelves and one page of the first shelf; each further shelf, Refresh and Load more is one request. No instance, world or friend is asked about.
- A calendar event with no banner shows its group's icon when VRChat sent one.
