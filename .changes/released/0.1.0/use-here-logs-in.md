---
kind: fixed
---
Log in to a logged out account when "Use here" is clicked in the System settings

## Release Note
"Use here" on a logged out account now logs in to it
Settings > System > "Use here" only remembered the account, so a logged out one stayed logged out. It now logs in with the saved password, or opens the login form. The browser keeps its current account until the login succeeds, and the login can be cancelled.
