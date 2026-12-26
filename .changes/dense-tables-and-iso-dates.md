---
kind: changed
---
Add a dense table density and use ISO 8601 for short dates too

## Release Note
Denser tables, ISO dates everywhere and age-gated instances kept out of the way
Table Density has a Dense choice, and is now also under Settings > Interface. With the ISO 8601 date format on, short dates follow it as well.
- Private to Bottom puts friends in private instances above those whose location is restricted (upstream #1770).
- Same Instance groups leave out age-gated instances while those are hidden (upstream #1770).
- Short dates read MM-DD HH:mm and days YYYY-MM-DD with ISO 8601 on (upstream #1126).
- A table cell's text no longer draws over the next column (upstream #1654).
- The visibility of a favorite group is translated (upstream #1645).
