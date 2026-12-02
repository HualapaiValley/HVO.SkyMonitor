- Linux x64 CameraAgent images now bundle and verify the custom-script sandbox tools and declare their
  package policy in an image label. The installer checks the declared policy on x64 images, and the
  Automations wizard refreshes stale script choices during preview and confirmation. Container
  systemd/cgroup delegation, ARM64 image qualification, and production qualification remain open. (#1767)
