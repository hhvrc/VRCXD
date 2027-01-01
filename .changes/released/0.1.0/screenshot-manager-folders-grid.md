---
kind: added
---
Browse screenshots across month folders, in a grid and by kind

## Release Note
Screenshot Manager: folders, grid and prints
Previous and next in the Screenshot Manager go on into the month folder before or after, and new buttons jump a whole folder. A grid view shows the folder's pictures, or the search results, as thumbnails. A Photos, Prints, Stickers and Emoji switch opens the newest picture of that kind, and the folder's name shows under the picture.
- Upstream 3db59411. Everything works on the Photos folder picked in this browser: prints, stickers and emoji kept in another folder are not seen.
- Thumbnails are made in the browser from the files, only for tiles near the screen and four at a time, and freed when the grid closes.
- Copy and Upload stay on a picture whose metadata cannot be read; Delete Metadata does not. The players list is no longer cut short.
