---
kind: fixed
---
Bring over a set of small upstream fixes

## Release Note
Small fixes from upstream
- An instance's languages no longer list "mul" (several languages) as a language of its own. Upstream 30f0e226 and 0c1ed137.
- The clock that marks a recent invite or invite request is kept until the page is reloaded, and a friend request leaves none. Upstream 9a8df2d2.
- Favorites, instance renames and instance announcements are sent to VRChat in the form it now documents: the favorite group as a list, an empty name to clear an instance's name, and an announcement without the location in its body. Upstream b21ad59b and 1d7f19fd.
- The New Instance dialog shows category and vibes, and languages and minimum avatar performance, side by side. Upstream 3e7f8d7e.
- Your own avatars are read from VRChat to the end of the list, so a short page no longer cuts it off.
