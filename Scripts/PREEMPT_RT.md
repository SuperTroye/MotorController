# PREEMPT_RT kernel on Raspberry Pi 5

Needs 64-bit Raspberry Pi OS. Try it on a spare SD card first. Checked against the Raspberry Pi documentation in December 2026.

Use [option A](#option-a-install-the-ready-made-kernel). [Option B](#option-b-build-the-kernel-pi-5-only), building it yourself, is only a fallback.

> **Note:** A real-time kernel mainly helps threads with real-time priority. MotorController's step thread runs at normal priority, so [measure](#test-latency) on the stock kernel first.

## Option A: install the ready-made kernel

Also works on the Pi 4: use `[pi4]` instead of `[pi5]` below.

1. Install the kernel:

   ```bash
   sudo apt update
   sudo apt install linux-image-rpi-v8-rt
   ```

2. Check that both files exist before going on:

   ```bash
   ls -lh /boot/firmware/kernel8_rt.img /boot/firmware/initramfs8_rt
   ```

3. Back up `config.txt` and open it:

   ```bash
   sudo cp /boot/firmware/config.txt /boot/firmware/config.txt.before-rt
   sudo nano /boot/firmware/config.txt
   ```

4. Add these lines at the end:

   ```ini
   [pi5]
   kernel=kernel8_rt.img
   auto_initramfs=1
   ```

5. Reboot, then [check that it is running](#check-that-it-is-running):

   ```bash
   sudo reboot
   ```

Once a version has proven stable, stop `apt` from moving to a newer one:

```bash
sudo apt-mark hold linux-image-rpi-v8-rt
```

To allow updates again:

```bash
sudo apt-mark unhold linux-image-rpi-v8-rt
```

## Check that it is running

```bash
uname -r
uname -v
```

- `uname -r` contains `v8-rt` for option A, and ends in `-rt-motor` for option B.
- `uname -v` must say `PREEMPT_RT`. The stock kernel only says `PREEMPT`.

## Go back to the stock kernel

```bash
sudo cp /boot/firmware/config.txt.before-rt /boot/firmware/config.txt
sudo reboot
```

If the Pi doesn't boot, put the SD card in a PC and restore `config.txt` there. It is on the small boot partition.

## Test latency

Run the same test on both kernels, with the Pi equally busy, and compare the `Max` values (microseconds).

```bash
sudo apt install rt-tests

# 4 threads, FIFO scheduling, 60 seconds
sudo cyclictest --policy=fifo --priority=80 -t 4 --duration=60 --quiet

# the same with round-robin scheduling
sudo cyclictest --policy=rr --priority=80 -t 4 --duration=60 --quiet
```

## Option B: build the kernel (Pi 5 only)

No patch is needed since Linux 6.12. The new kernel goes in its own folder, so the stock kernel stays intact. `apt` doesn't update a kernel built this way.

1. Get the tools and the source:

   ```bash
   sudo apt install git bc bison flex libssl-dev make
   git clone --depth=1 https://github.com/raspberrypi/linux
   cd linux
   ```

2. Start from the default Pi 5 configuration, and add real-time support and a recognizable name:

   ```bash
   make bcm2712_defconfig
   ./scripts/config --enable EXPERT --enable PREEMPT_RT --set-str LOCALVERSION "-v8-16k-rt-motor"
   make olddefconfig
   ```

3. Check the result. This must print `CONFIG_PREEMPT_RT=y`; if not, stop here:

   ```bash
   grep "^CONFIG_PREEMPT_RT=" .config
   ```

   To set it by hand instead, install `libncurses-dev` and run `make menuconfig`. Under **General setup**, enable **Configure standard kernel features (expert users)**, then **Fully Preemptible Kernel (Real-Time)**.

4. Build, which can take hours, and install the modules:

   ```bash
   make -j6 Image.gz modules dtbs
   sudo make -j6 modules_install
   ```

5. Copy the kernel, device trees and overlays to their own folder:

   ```bash
   sudo mkdir -p /boot/firmware/rt/overlays
   sudo cp arch/arm64/boot/Image.gz /boot/firmware/rt/kernel_2712.img
   sudo cp arch/arm64/boot/dts/broadcom/*.dtb /boot/firmware/rt/
   sudo cp arch/arm64/boot/dts/overlays/*.dtb* /boot/firmware/rt/overlays/
   sudo cp arch/arm64/boot/dts/overlays/README /boot/firmware/rt/overlays/
   sudo cp /boot/firmware/cmdline.txt /boot/firmware/rt/
   ```

6. Back up `config.txt` and open it:

   ```bash
   sudo cp /boot/firmware/config.txt /boot/firmware/config.txt.before-rt
   sudo nano /boot/firmware/config.txt
   ```

7. Add these lines at the end, instead of those of option A. The initramfs is off because the existing one belongs to the stock kernel.

   ```ini
   [pi5]
   os_prefix=rt/
   auto_initramfs=0
   ```

8. Reboot, then [check that it is running](#check-that-it-is-running):

   ```bash
   sudo reboot
   ```
