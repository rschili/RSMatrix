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

If the browser goes blank after you submit the registration form and RSMatrix keeps waiting, your account may already exist. We saw this on `continuwuity.rocks`. Select **Cancel** in RSMatrix, then try **Sign in** with your new Matrix ID and password before registering again.

### Logs

Open **App settings → Log** from the menu at the bottom left to find the log folder. Desktop appends to `desktop.log` across restarts and keeps up to four older files, about 2 MiB each. To capture request timings, enable **Debug logging**, save changes and reproduce the problem. Turn it off again afterwards. `--verbose` keeps debug logging on for that run.

The files omit request and response bodies, full URLs and exception messages. Review logs before sharing them: timestamps and operations can still reveal activity. Console output can contain more detail.
