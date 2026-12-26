# Assistant Prompts and Feedback

`fbmcp-c` stores installation-specific instructions for the AI assistant (`fbmcp-assist`) per dashboard vertical and collects user ratings on assistant responses (`src/Fbmcp.Api.Core/Assistant/`, `src/Fbmcp.Api/Operator/AssistantEndpoints.cs`).

## Assistant Prompts

Implemented in `AssistantPromptService` and stored in `assistant_prompts`:

- Keyed by `preset` (vertical name, max 16 chars) with `instructions` (max 2,000 chars), `starters` (jsonb list of suggested starter questions), `updated_by`, and `version` concurrency token.
- `fbmcp-assist` reads these prompts to customize system instructions and starter suggestions per vertical.

## Assistant Feedback

Implemented in `AssistantFeedbackService` and stored in `assistant_feedback`:

- Records thumbs-up/down ratings (`rating`, `preset`, `model`, `question` max 2,000 chars, `answer` max 4,000 chars, `comment` max 1,000 chars, `user_id`, `user_name`, `created_at`).
- Any signed-in user can submit feedback; only admins can list collected feedback to refine prompts.

## Endpoints

| Method | Path | Policy | Description |
| --- | --- | --- | --- |
| `GET` | `/api/v1/assistant/prompts` | `Viewer` | Lists assistant prompt configurations for all verticals. |
| `GET` | `/api/v1/assistant/prompts/{preset}` | `Viewer` | Returns the assistant prompt and `ETag` for one vertical. |
| `PUT` | `/api/v1/assistant/prompts/{preset}` | `Operator` | Updates a vertical's instructions and starter prompts (`412` on `If-Match` mismatch). |
| `POST` | `/api/v1/assistant/feedback` | `Viewer` | Submits a thumbs-up or thumbs-down rating on an assistant answer. |
| `GET` | `/api/v1/assistant/feedback` | `Admin` | Lists submitted assistant feedback ordered by time. |
