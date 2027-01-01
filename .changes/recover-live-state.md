---
kind: fixed
---
Recover pending presence and refresh account data after connection gaps

## Release Note
Live updates
The server resumes pending presence changes after a Redis timeout and retries temporary storage failures before sending notifications. Restored sessions catch up on friends and notifications once the pipeline opens.
