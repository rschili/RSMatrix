# RSMatrix Desktop

My personal Matrix chat app built on the RSMatrix SDK and [Avalonia](https://avaloniaui.net). It's how I use Matrix every day.
Text only, no audio/video, other than that is it pretty complete, though the admin and management features have little real world testing yet.

![Two accounts in the sidebar and a chat with a picture, a formatted list, reactions and a thread](images/desktop-chat.png)

![A second account with formatted messages and a Markdown draft](images/desktop-accounts.png)

![Appearance settings with themes and message layouts](images/desktop-settings.png)

Encrypted rooms work once the device is verified from another device or with the recovery key. See [encryption](encryption.md) for what is supported.

## Running it

From the repository, with the .NET 11 SDK:

```sh
dotnet run --project src/RSMatrix.Desktop
```

## Troubleshooting

### Blank browser page after creating an account

If the browser goes blank after you submit the registration form and RSMatrix keeps waiting, your account may already exist. We saw this on `continuwuity.rocks`. Select **Cancel** in RSMatrix, then try signing in with your new Matrix ID and password.

### Reports and logs

**App settings → Troubleshooting** counts unreadable events and invalid sync responses across all accounts since startup. You can inspect the last 10 reports.

The same page opens the log folder. Desktop appends to `desktop.log` across restarts and keeps up to four older files, about 2 MiB each. Review logs before sharing them.
