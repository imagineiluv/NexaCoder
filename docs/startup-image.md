# Desktop startup image

Set the build process environment variable `NexaSplashDirectory` to an absolute directory containing the approved `NexaCoder.jpg` before running `build.ps1`. The desktop executable embeds this single image. Keep the source artwork outside the repository.

If built without the embedded image, the desktop app looks for `Splash\NexaCoder.jpg` next to the executable. Missing or unreadable artwork does not prevent startup. The CLI has no splash screen.
