# Assistant prompts and ratings

fbmcp-c keeps two things for the AI assistant (fbmcp-assist in fbmcp-ai): each vertical's notes from the installation, and the users' ratings of answers. fbmcp-assist holds no database, so it reads the notes from here.

## Prompts per vertical

A vertical is the kind of data a workspace shows: `monitoring`, `schools`, `hotels`, `financial`, `real-estate`, or `general` for everything else. fbmcp-assist ships a description of each vertical. An installation adds its own notes on top, for example "We have 120 rooms; the season runs from April to October", and may replace the starter questions.

| Call | Role | Does |
|---|---|---|
| `GET /api/v1/assistant/prompts` | viewer | Every vertical, with its notes; a vertical nobody edited has empty notes and version 0 |
| `GET /api/v1/assistant/prompts/{preset}` | viewer | One vertical; 404 for an unknown one |
| `PUT /api/v1/assistant/prompts/{preset}` | operator | Replaces the notes and starters, only on top of the version in `If-Match`; 412 when someone saved first |

- **Notes** (`instructions`): at most 2,000 characters. Control characters are removed. The assistant reads them as facts about the installation, under its own rules.
- **Starters**: at most 6 questions of at most 120 characters; duplicates are dropped, case ignored. `null` keeps the shipped questions.
- Each save writes a `portal_actions` entry `assistant.prompt.saved`.
- The ETag is `"p{version}"`.

## Ratings

| Call | Role | Does |
|---|---|---|
| `POST /api/v1/assistant/feedback` | viewer | Stores a thumbs up or down: the question, the answer's text, the vertical, the model and an optional comment |
| `GET /api/v1/assistant/feedback?rating=&preset=&page=` | admin | The ratings, newest first, 25 per page, with the counts of up and down |

- Question at most 2,000 characters, answer at most 4,000, comment at most 1,000.
- The user's id and name come from the token.
- Only the newest 5,000 ratings are kept.
- Admins read the ratings in daph's Settings > AI prompts, to see where the prompt needs a note.
