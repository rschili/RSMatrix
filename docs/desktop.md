# RSMatrix Desktop

My personal Matrix chat app built on the RSMatrix SDK and [Avalonia](https://avaloniaui.net). It's how I use Matrix every day.
Text only, no audio/video, other than that is it pretty complete, though the admin and management features have little real world testing yet.

![Chat with replies, reactions, a thread and code](images/desktop-chat.png)

![Images, file attachments and replies](images/desktop-media.png)

![Appearance settings with themes and message layouts](images/desktop-settings.png)

Encrypted rooms work once the device is verified from another device or with the recovery key. See [encryption](encryption.md) for what is supported.

## Running it

From the repository, with the .NET 11 SDK:

```sh
dotnet run --project src/RSMatrix.Desktop
```

## Troubleshooting

Open **App settings → Log** from the menu at the bottom left to find the log folder. Desktop appends to `desktop.log` across restarts and keeps up to four older files, about 2 MiB each. To capture request timings, enable **Debug logging**, save changes and reproduce the problem. Turn it off again afterwards. `--verbose` keeps debug logging on for that run.

The files omit request and response bodies, full URLs and exception messages. Review logs before sharing them: timestamps and operations can still reveal activity. Console output can contain more detail.
