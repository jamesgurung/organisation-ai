# Organisation AI

Organisation AI is a free, open-source web application that empowers your entire organisation with access to advanced AI chat capabilities&mdash;without the burden of costly per-user licenses.

Deploy effortlessly to Microsoft Azure and run OpenAI models hosted in Azure AI Foundry.

![Screenshot of Organisation AI](examples/screenshot.png)

Originally known as *Teacher AI* for its focus on supporting staff in schools, this app has been upgraded to meet the needs of any organisation, from businesses to nonprofits.

### Features

- A clean, professional chat interface
- Access to the latest OpenAI language models
- Customisable prompt presets for different teams
- Web search
- File search over vector stores
- Image generation
- Understanding of uploaded images
- Voice-to-voice conversations
- Chat history
- Automated content moderation and manual review
- Configurable weekly spend limits
- Usage and cost dashboard
- Support for all screen sizes including mobile
- Single sign-on (SSO) using Microsoft 365

### Setup

1. Create an [Azure AI Foundry](https://ai.azure.com/) project and deploy the OpenAI models that you would like to use.

2. Create a general purpose v2 storage account in Microsoft Azure, and within it create:
    - Tables: `conversations`, `spend`, and `review`
    - Blob containers: `conversations` and `config`

3. Within the `config` blob container, upload a blank file `keys.xml`. Generate a SAS URL for this file with read/write permissions and a distant expiry. This will be used to store the application's data protection keys so that auth cookies persist across app restarts.

4. Within the `config` blob container, create a file `models.json` with the following format. Each model name needs to match a deployment in your Azure AI Foundry project.

    ```json
    [
      {
        "name": "gpt-5.6-sol",
        "costPer1MInputTokens": 5.00,
        "costPer1MCachedInputTokens": 0.50,
        "costPer1MCacheWriteTokens": 6.25,
        "costPer1MImageInputTokens": null,
        "costPer1MImageCachedInputTokens": null,
        "costPer1MImageOutputTokens": null,
        "costPer1MAudioInputTokens": null,
        "costPer1MAudioCachedInputTokens": null,
        "costPer1MOutputTokens": 30.00,
        "costPer1MAudioOutputTokens": null,
        "costPer1KWebSearchCalls": 10.00,
        "costPer1KFileSearchCalls": 2.50
      }
    ]
    ```

    `costPer1MCacheWriteTokens` is optional; if it is omitted or `null`, cache writes are billed at the model's normal input token rate. If a preset enables web search, the selected model must include `costPer1KWebSearchCalls`. If a preset enables file search by setting `vectorStore`, the selected model must include `costPer1KFileSearchCalls`.

5. Within the `config` blob container, create a file `users.csv` with the following format:

    ```csv
    Email,UserGroup
    test@example.com,staff
    ```

6. For each user group configured in `users.csv`, create a file `<usergroup>.json` with the following format:

    ```json
    {
      "allowUploads": true,
      "introMessage": "This service is for work-related queries only.",
      "presets": [
        {
          "id": "default",
          "title": null,
          "category": null,
          "introduction": null,
          "instructions": "You are a helpful AI assistant.",
          "model": "gpt-5.6-sol",
          "imageModel": null,
          "maxTurns": null,
          "temperature": null,
          "reasoningEffort": "none",
          "voice": null,
          "webSearch": false,
          "vectorStore": null
        }
      ],
      "reviewers": [ "reviewer@example.com" ],
      "showPresetDetails": true,
      "stopCommands": [
        {
          "token": "[offtopic]",
          "message": "This is off-topic."
        }
      ],
      "userMaxWeeklySpend": 2.00
    }
    ```

    Our [examples](examples) folder contains sample configuration files for a secondary school.

    The settings are:

    - `allowUploads` - whether users in this group can upload files
    - `introMessage` - a message to display to users on the homepage in Markdown format, e.g. you may include a link to your organisation's AI policy
    - `presets` - an array of preset prompt templates that will be available to users from the sidebar
        - `id` - the ID of the preset, which is a unique string without spaces; use the ID `default` to specify the default preset which loads at the start
        - `title` - the title of the preset, displayed in the sidebar
        - `category` - the category of the preset, displayed as a heading in the sidebar
        - `introduction` - the message to display when this preset is selected, in Markdown format (note that this is not sent to the language model)
        - `instructions` - the system instructions to send to the language model along with the user's message
        - `model` - the OpenAI model to use for this preset, as configured below
        - `imageModel` (optional) - when set to a GPT Image model such as `gpt-image-2`, enables Responses API image generation for this preset
        - `maxTurns` (optional) - a positive integer limiting the number of user turns in a text conversation; omitted, `null`, zero, or negative values allow unlimited turns
        - `temperature` (optional) - the temperature to use, where supported by the model
        - `reasoningEffort` (optional) - the reasoning effort to use, where supported by the model
        - `voice` (optional) - when set, this enables speech-to-speech mode using the specified voice
        - `webSearch` (optional) - when `true`, enables Responses API web search
        - `vectorStore` (optional) - when set to an existing vector store ID such as `vs_abc123`, enables Responses API file search over that vector store; the vector store must already exist and file ingestion must be completed
    - `reviewers` - an array of users to give reviewer access, which allows them to retrospectively review all AI conversations in this group
    - `showPresetDetails` - whether to show the preset details, such as the system instructions and model name, to the user
    - `stopCommands` - specific strings that, if received from the language model, will stop the conversation and display a customised message; this needs to be used in conjunction with the model `instructions` above, and can be useful for safety purposes
        - `token` - the exact text to match in the language model's output (e.g. `[OFF TOPIC]`)
        - `message` - the warning to display to the user, in Markdown format
    - `userMaxWeeklySpend` - the amount each user is allowed to spend per week; resets Sundays (OpenAI token usage is retrospective, so users might slightly exceed the limit before restrictions apply)
 
7. Create an Azure app registration.
    - Name - `Organisation AI`
    - Redirect URI - `https://<app-website-domain>/signin-oidc`
    - Implicit grant - ID tokens
    - Supported account types - Accounts in this organizational directory only
    - API permissions - `Microsoft Graph - User.Read`
    - Token configuration - add an optional claim of type ID: `upn`
    - Certificates & secrets - create a new client secret

8. Create an Azure App Service web app.
    - Publish mode - Container
    - Operating system - Linux
    - Image source - Other container registries
    - Container name - `main`
    - Access type - Public
    - Registry server URL - `https://index.docker.io`
    - Image and tag - `jamesgurung/organisation-ai:latest`
    - Port - 8080
    - Startup command: (blank)

9. Configure the application settings as described below.

    #### Bootstrap settings

    If you wish to load settings from Azure App Configuration, specify one of the following:

    - `AppConfigurationEndpoint` - Azure App Configuration endpoint. Enable the App Service's system-assigned managed identity and grant it the App Configuration Data Reader role.
    - `ConnectionStrings:AppConfiguration` - Azure App Configuration connection string.

    #### Azure App Configuration

    The remaining application settings are loaded from the `Shared:*` and `OrgAI:*` keys in Azure App Configuration, or from your local configuration:

    - `AIFoundryApiKey` - the API key for your Azure AI Foundry project
    - `AIFoundryEndpoint` - the endpoint URL for your Azure AI Foundry deployment, e.g. `https://<project>.cognitiveservices.azure.com/`
    - `AIFoundryProjectEndpoint` - optional Foundry project URL for presets that use file search, e.g. `https://<resource>.services.ai.azure.com/api/projects/<project>`. Set each preset's `vectorStore` to its store ID in that project and use the Foundry resource key in `AIFoundryApiKey`.
    - `AppWebsite` - the host name where this app will be hosted, e.g. `example.com`
    - `DataProtectionBlobUri` - the SAS URL for the keys file you created earlier
    - `MicrosoftClientId` - the client ID of your Azure app registration
    - `MicrosoftClientSecret` - the client secret of your Azure app registration
    - `MicrosoftTenantId` - your Azure tenant ID
    - `StorageAccountKey` - the key for your Azure Storage account
    - `StorageAccountName` - the name of your Azure Storage account
    - `OrganisationName` - the name of your organisation
    - `SyncApiKey` - a secret key to be used when updating the `users.csv` file with an automated script (optional)
    - `TitleSummarisationModel` - the deployment which will be used to summarise titles, e.g. `gpt-5.6-luna`; it must also be configured in `models.json`

### Updating configuration files

To make changes to users or user groups after deployment, you can edit the files in the `config` blob container. A user with reviewer access must then navigate to `/api/refresh` for the changes to take effect.

### Contributing

If you have a question or feature request, please open an issue.

To contribute improvements to this project, or to adapt the code for the specific needs of your organisation, you are welcome to fork the repository.

Pull requests are welcome; please open an issue first to discuss.
