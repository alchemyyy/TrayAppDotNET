# Task Manager performance data

The TMTADN Performance page builds its own snapshots from Windows APIs and
providers. It does not read, scrape, or calibrate against values displayed by
Windows Task Manager. Differences in sample timing, provider behavior, and the
filtering rules below can therefore produce different values. [Snapshot
pipeline](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Services/PerformanceSnapshotService.cs)

## Common sampling behavior

- An app-owned, normal-priority worker starts with TMTADN and continues
  sampling while the window is hidden or another page is selected. The sample
  interval is configurable from 1 to 60,000 milliseconds and defaults to
  1,000 milliseconds.
- Every provider runs on that one worker, so a single blocking call delays every
  value. A capture that takes longer than one second is logged with the time
  spent in each provider.
- CPU, GPU, network, and disk rates use successive counter reads. The first
  sample after application startup establishes a baseline and is not shown as
  a valid rate.
- Every value that can fail has an explicit availability flag. The UI shows
  `Unavailable` or a collecting state instead of treating a missing sample as
  a measured zero.
- Snapshot history is retained even when the Performance page does not exist,
  then replayed when the page opens. History length is configurable from 1 to
  60 minutes and defaults to 1 minute. The maximum retained sample count is
  `history length / sample interval`; time still advances through unavailable
  samples so gaps do not stretch old data across the graph.
- At exit, the graph values of the snapshots inside the history length and the
  tray graph's samples are written to `performance-history.bin` in the app
  data folder on a worker thread that shutdown waits on for at most two
  seconds. At launch, samples whose wall-clock capture time is still inside
  their graph's window (the history length, or the tray graph's 15 seconds)
  are re-anchored to the monotonic clock by age and seeded back, and the file
  is deleted. Only expiring graph values are stored; running maxima and device
  metadata come from the first live sample. Turning off **Keep graph history
  across restarts** stops the save, and a launch with it off deletes any saved
  file.
- Graphs join neighboring samples only while they are at most
  `max(5 s, 2 × sample interval)` apart; a longer stretch without samples is
  drawn as a gap.

[Sampling implementation](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Services/PerformanceSnapshotService.cs)
[Snapshot contract](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Models/PerformanceSnapshot.cs)
[History implementation](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Models/PerformanceHistory.cs)

## CPU

Aggregate and per-logical-processor utilization come from successive
`NtQuerySystemInformation(SystemProcessorPerformanceInformation)` reads. TMTADN
computes busy time from the idle, kernel, and user deltas; the highest logical
processor is the maximum valid per-processor result. The first read only primes
the delta baseline. [Windows API](https://learn.microsoft.com/en-us/windows/win32/api/winternl/nf-winternl-ntquerysysteminformation)
[Implementation](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Services/SystemPerformanceSampler.cs)

Sockets, cores, logical processors, and cache sizes come from
`GetLogicalProcessorInformationEx`. Base speed is the average of the
per-processor `MaxMhz` values returned by `CallNtPowerInformation`. Speed and
highest recorded speed are measured from the `_Total` `Actual Frequency`
counter, the source Windows Task Manager uses; see
[Task Manager CPU frequency](task_manager_cpu_frequency.md). Commit, cache, and
pool values come from `K32GetPerformanceInfo`; uptime comes from
`GetTickCount64`.
[Topology](https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/nf-sysinfoapi-getlogicalprocessorinformationex)
[Power information](https://learn.microsoft.com/en-us/windows/win32/api/powrprof/nf-powrprof-callntpowerinformation)
[Performance information](https://learn.microsoft.com/en-us/windows/win32/api/psapi/nf-psapi-getperformanceinfo)
[Implementation](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Services/SystemPerformanceMetadataReader.cs)

Processes, threads, and handles are counted the way Windows Task Manager
counts them. `Taskmgr.exe` 10.0.26100.9278 fills its CPU page values in
`WdcApplicationsMonitor::Update`, which walks one
`NtQuerySystemInformation(SystemProcessInformation)` snapshot, counts every
entry, and adds each entry's `NumberOfThreads` and `HandleCount`, the Idle
process included. TMTADN performs the same walk.
[Process walk](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Services/SystemProcessSnapshot.cs)

`K32GetPerformanceInfo` also returns these counts, but KernelBase 10.0.26100.9444
reads them from `NtQuerySystemInformation` information class 253, three
kernel-wide counters, and they are not the process sums. Ten back-to-back reads
of both sources on the test system:

| Count | Information class 253 minus the process sum |
| --- | --- |
| Processes | 0 |
| Threads | -144 in nine reads and -151 in one; the Idle process's `NumberOfThreads` was 144 |
| Handles | +13,667 to +13,989, each within 34 of the System process's `HandleCount` in the same pass |

The two queries are not atomic, so the differences also carry threads and
handles created or closed between them.

One walk took a median 13.3 ms on the test system, with about 960 processes,
18,500 threads, and a 2 MB snapshot, so the walk only runs while the
Performance page is shown. The counts read `Unavailable` until the first walk
after the page opens; opening the page requests a sample immediately.

The CPU name is read from
`HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0\ProcessorNameString`.
Virtualization reports the firmware feature flag exposed by
`IsProcessorFeaturePresent`; it is not inferred from utilization data.

On AMD systems, the snapshot also carries exact logical-processor-to-CCD
membership used by the Detailed CPU view's per-CCD graphs. The reader prefers
Windows processor-die records and falls back to affinity-pinned AMD
extended-topology CPUID queries; it does not infer CCD boundaries from shared
L3 masks. It does attach each CCD's Windows-reported L3 size, which labels the
stacked-cache CCD of an X3D part. [AMD CCD topology](task_manager_amd_ccd_topology.md)

On every vendor, the snapshot carries the core efficiency classes Windows
reports, split by level-3 cache placement, for the Detailed view's performance
core, efficiency core, and low power efficiency core graphs.
[CPU core classes](task_manager_cpu_core_classes.md)

## Memory

Physical total, available, used, and utilization values come from
`GlobalMemoryStatusEx`. Installed RAM comes from
`GetPhysicallyInstalledSystemMemory`. Committed memory, commit limit, cache,
paged pool, and non-paged pool come from the same `K32GetPerformanceInfo`
snapshot used by the CPU view. The Memory row always exists, but unavailable
fields remain marked unavailable. [Physical memory](https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/nf-sysinfoapi-globalmemorystatusex)
[Installed memory](https://learn.microsoft.com/en-us/windows/win32/api/sysinfoapi/nf-sysinfoapi-getphysicallyinstalledsystemmemory)
[Implementation](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Services/SystemPerformanceSampler.cs)

## GPU

Utilization is read from the English PDH wildcard counter
`\GPU Engine(*)\Utilization Percentage`; dedicated and shared usage come from
the corresponding `\GPU Adapter Memory(*)` counters. Process instances for the
same physical engine are summed and capped at 100 percent. Device utilization
is the busiest engine, not the sum of all engines. [PDH wildcard arrays](https://learn.microsoft.com/en-us/windows/win32/api/pdh/nf-pdh-pdhgetformattedcounterarrayw)

DXGI supplies adapter names, capacities, LUIDs, PCI identity fields, and the
software-adapter flag. TMTADN then applies these filters:

1. A PDH adapter tuple must have a matching LUID in the DXGI enumeration.
2. D3DKMT supplies the physical-adapter hardware PNP key for each tuple.
3. Tuples with the same canonical PNP key collapse into one physical GPU row.
4. `ROOT` and `SWD` PNP enumerators are rejected as software-enumerated display
   devices.

[DXGI adapter metadata](https://learn.microsoft.com/en-us/windows/win32/api/dxgi/ns-dxgi-dxgi_adapter_desc1)
[D3DKMT PNP identity](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/d3dkmthk/ns-d3dkmthk-_d3dkmt_query_physical_adapter_pnp_key)
[Implementation](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Services/GPUPerformanceSampler.cs)

The canonical hardware PNP key is also the preferred persisted ID. A D3DKMT
unique adapter GUID, PCI tuple, and finally boot-local LUID are progressively
weaker fallbacks. If the WDDM PDH counters are unavailable, DXGI metadata may
still produce a GPU row whose live values are unavailable.

## Network

Network rows come directly from `GetIfTable2` and `MIB_IF_ROW2`. Receive and
send rates are deltas of `InOctets` and `OutOctets` divided by monotonic elapsed
time; link speeds, names, descriptions, and interface GUIDs come from the same
row. [Interface table](https://learn.microsoft.com/en-us/windows-hardware/drivers/network/getiftable2)
[Interface fields](https://learn.microsoft.com/en-us/windows/win32/api/netioapi/ns-netioapi-mib_if_row2)

An interface is shown only when all of these are true:

- `HardwareInterface` and `ConnectorPresent` are set.
- Operational status is `Up` and `NotMediaConnected` is clear.
- `FilterInterface` and `EndPointInterface` are clear.
- The interface type is neither software loopback nor tunnel.

This intentionally removes disconnected adapters, loopbacks, tunnels, WAN
miniports, filter bindings, and most virtual or software endpoints. It also
means a real but disconnected NIC is hidden until it connects. The interface
GUID is the preferred persisted ID; the interface LUID is only a fallback.
[Filtering implementation](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Services/NetworkPerformanceSampler.cs)

## Disk

TMTADN calls `QueryDosDeviceW(NULL, ...)` and selects every exposed
`PhysicalDriveN` name. This includes exposed physical disks without a mounted
drive-letter volume and avoids guessing disk numbers with an index-probing
loop. Ready fixed or removable volumes are mapped back to their physical disk
with `IOCTL_STORAGE_GET_DEVICE_NUMBER`; their labels and space totals are then
merged into that disk row. The drive type is checked before readiness, so mapped
network shares and optical drives are never probed; a readiness query against a
disconnected share can block for about 21 seconds. [DOS device enumeration](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-querydosdevicew)
[Volume mapping](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-ioctl_storage_get_device_number)

Hardware vendor/product text and serial data come from
`IOCTL_STORAGE_QUERY_PROPERTY`. The preferred persisted ID is a deterministic,
device-associated identifier from `StorageDeviceIdProperty` (VPD page 0x83),
followed by the serial number and finally `PhysicalDriveN`. The physical-number
fallback can change after a reboot or hot-plug. [Storage queries](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-ioctl_storage_query_property)
[Device ID descriptor](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ns-winioctl-storage_device_id_descriptor)

Capacity comes from `IOCTL_DISK_GET_DRIVE_GEOMETRY_EX`. Active time, read and
write rates, response time, and queue depth are calculated from successive
`IOCTL_DISK_PERFORMANCE` snapshots. Disk rows are titled `Disk N (C:, D:)` and
show the hardware model as the description; bus labels such as `SSD (NVMe)` are
not part of the presentation. [Disk geometry](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-ioctl_disk_get_drive_geometry_ex)
[Disk counters](https://learn.microsoft.com/en-us/windows/win32/api/winioctl/ni-winioctl-ioctl_disk_performance)
[Implementation](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Services/DiskPerformanceSampler.cs)

## Device order and lifetime

The default category priority is CPU, Memory, GPU, Network, Disk and can be
reordered in settings. A drag stores the visible rows by stable device ID.
Newly discovered or otherwise unconfigured devices are inserted beside their
category according to the configured priority without disturbing explicitly
ordered rows. [Ordering rules](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/Models/PerformanceDeviceOrdering.cs)

When a device disappears, its row and graph history are removed. Its persisted
order ID is retained so it can recover its previous position if the device
returns. Presentation formatting is separate from sampling and does not alter
the measured values. [Page integration](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/UI/Performance/PerformancePage.cs)
[Presentation mapping](https://github.com/alchemyyy/TrayAppDotNET/blob/main/TaskManagerTrayAppDotNET/src/UI/Performance/PerformanceDevicePresentation.cs)
