# Project video sequence

Each project owns an ordered list of videos. A video can come from a local file or YouTube, and its capture sessions are blocks linked through `project_video_id`. Adding a continuation creates the next video in that project without moving or rewriting dialogue, evidence, review, or dubbing records from earlier videos.

The project properties endpoint reports capture, dialogue review, approved dubbing, and character counts at project, video, and block levels. Capture progress for an active block is supplied from the live session status; completed blocks remain persisted in the database.

## Future real-capture mapping

For live game capture, keep the same hierarchy: the project represents the full game, and each ordered project video represents a chapter, stage, mission, or other selectable game section. A live session should attach to the selected section while retaining its existing game/window capture identity. Do not create a new project for each chapter, and do not assume every project video must be a media file.
