# ClubHub Help Chat

Chat is available on ClubHub Web and Admin Web after sign-in. The catalog in `src/Gateway/ApiGateway/Help/help-topics.json` contains user instructions, supported questions, and approved navigation identifiers. Keep each topic aligned with its screen, role, and club permission. Frontends own the actual routes.

## Local and QA

1. Set `HelpChat__Enabled=true` on ApiGateway and restart the Gateway. Set `VITE_HELP_CHAT_ENABLED=true` on each frontend and restart Vite or rebuild the frontend. The existing entry points show the guided tour when these frontend flags are off.
2. With external requests disabled, test in Vietnamese as Student, Club BOD, Student Affairs, and System Admin. Include ambiguous questions and navigation from different clubs and semesters. Chat reads the effective club scope from ClubService.
3. To validate the proxy in QA, set `HelpChat__AllowExternal=true`, provision a new `HelpChat__ApiKey` via the Gateway's secret configuration, and use synthetic questions. The default model is `gpt-5.6-luna` and the default HTTPS base URL is `https://chat.aikeygiare.store/api/proxy/text-chat/v1`. Use `HelpChat__Model` or `HelpChat__BaseUrl` to override them if needed.
4. Keep external requests disabled for real users until the team has approved how third-party processing handles user messages. Pattern checks only recognize common sensitive formats. The proxy receives the question and catalog identifiers and labels, and only an eligible identifier can be accepted.

With Docker Compose, use `HELP_CHAT_ENABLED`, `HELP_CHAT_ALLOW_EXTERNAL`, `HELP_CHAT_API_KEY`, `HELP_CHAT_MODEL`, and `HELP_CHAT_BASE_URL` as the corresponding Gateway environment inputs.
