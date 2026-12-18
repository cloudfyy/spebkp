#!/usr/bin/env bash
set -euo pipefail

fail() { echo "$*" >&2; exit 1; }

if [[ $# -ne 1 || $EUID -ne 0 ]]; then
    echo "Usage (as root): Mount-SpeWorkerDataDisk.sh <absolute-data-disk-directory>" >&2
    exit 2
fi

directory=$1
if [[ $directory != /* || $directory == / || $directory == *\\* || $directory == *[[:cntrl:]]* ]] ||
    ! resolved=$(realpath -m -- "$directory") || [[ $resolved != "$directory" ]]; then
    fail "The Worker data disk directory must be absolute and cannot traverse a symbolic link."
fi

if mounted=$(findmnt --noheadings --raw --output 'MAJ:MIN' --mountpoint "$directory"); then
    [[ $mounted =~ ^[0-9]+:[0-9]+$ ]] || fail "Could not uniquely identify the existing Worker data disk mount."
elif [[ $? -ne 1 || -n $mounted ]]; then
    fail "Could not check the existing Worker data disk mount."
fi

disk=
for link in /dev/disk/azure/scsi1/lun0 /dev/disk/azure/data/by-lun/0; do
    [[ -b $link ]] || continue
    candidate=$(realpath -e -- "$link") || fail "Could not resolve Azure data disk LUN 0."
    if [[ -n $disk && $disk != "$candidate" ]]; then
        [[ -z $mounted ]] || exit 0
        fail "The Azure data disk LUN 0 aliases point to different devices."
    fi
    disk=$candidate
done
if [[ -z $disk ]]; then
    [[ -z $mounted ]] || exit 0
    fail "Could not identify Azure data disk LUN 0. Mount the approved data disk manually."
fi

inventory=$(lsblk --raw --noheadings --paths --output 'NAME,TYPE,MAJ:MIN' -- "$disk") ||
    fail "Could not inspect Azure data disk LUN 0."
mapfile -t devices <<< "$inventory"
read -r disk_name disk_type disk_id <<< "${devices[0]}"
volume=$disk
volume_id=$disk_id
volume_type=disk
if [[ ${#devices[@]} -eq 2 ]]; then
    read -r volume volume_type volume_id <<< "${devices[1]}"
fi
if [[ $disk_name != "$disk" || $disk_type != disk || ! $disk_id =~ ^[0-9]+:[0-9]+$ ||
    ! $volume_id =~ ^[0-9]+:[0-9]+$ || ${#devices[@]} -gt 2 ||
    ( ${#devices[@]} -eq 2 && $volume_type != part ) ]]; then
    [[ -z $mounted ]] || exit 0
    fail "LUN 0 must be a dedicated disk with at most one partition."
fi
[[ -z $mounted || $mounted == "$volume_id" ]] || exit 0

active_devices=$(findmnt --noheadings --raw --output 'MAJ:MIN') ||
    fail "Could not check whether Azure data disk LUN 0 is already in use."
expected_mounts=0
[[ -z $mounted ]] || expected_mounts=1
matching_mounts=0
while IFS= read -r active; do
    if [[ $active == "$disk_id" || $active == "$volume_id" ]]; then
        ((++matching_mounts))
    fi
done <<< "$active_devices"
(( matching_mounts == expected_mounts )) || fail "Azure data disk LUN 0 is already in use at another mount point."

metadata=$(blkid --probe --output export -- "$volume") ||
    fail "LUN 0 has no single existing filesystem. No disk was formatted."
fstype= uuid=
while IFS='=' read -r field value; do
    case "$field" in
        TYPE) fstype=$value ;;
        UUID) uuid=$value ;;
    esac
done <<< "$metadata"
if [[ ( $fstype != ext4 && $fstype != xfs ) || ! $uuid =~ ^[[:xdigit:]]{8}(-[[:xdigit:]]{4}){3}-[[:xdigit:]]{12}$ ]]; then
    fail "LUN 0 must contain one existing ext4 or XFS filesystem. No disk was formatted."
fi
identified=$(blkid --cache-file /dev/null --match-token "UUID=$uuid" --output device) ||
    fail "Could not verify the filesystem UUID."
[[ $identified == "$volume" ]] || fail "The filesystem UUID does not uniquely identify the Azure LUN 0 volume."

fstab=/etc/fstab
[[ -f $fstab && ! -L $fstab ]] || fail "Expected a regular /etc/fstab file."
if entries=$(findmnt --fstab --evaluate --raw --noheadings --output 'SOURCE,TARGET'); then
    :
else
    [[ $? -eq 1 && -z $entries ]] || fail "Could not read the filesystem table."
    if grep -Eq '^[[:space:]]*[^#[:space:]]' "$fstab"; then
        fail "Could not read the existing filesystem table entries."
    elif [[ $? -ne 1 ]]; then
        fail "Could not inspect the filesystem table."
    fi
fi

has_entry=false
while read -r source target; do
    [[ -n $source ]] || continue
    [[ -n $target ]] || fail "Could not parse a filesystem table entry."
    printf -v source '%b' "$source"
    printf -v target '%b' "$target"
    same_volume=false
    case "$source" in
        "$volume"|"UUID=$uuid"|"/dev/disk/by-uuid/$uuid") same_volume=true ;;
    esac
    if [[ $target == "$directory" ]]; then
        [[ $same_volume == true && $has_entry == false ]] ||
            fail "The filesystem table already configures this mount point differently. Review /etc/fstab."
        has_entry=true
    elif [[ $same_volume == true ]]; then
        fail "The filesystem table already configures Azure LUN 0 at another mount point. Review /etc/fstab."
    fi
done <<< "$entries"

if [[ -z $mounted ]]; then
    mkdir -p -- "$directory"
    [[ $(realpath -e -- "$directory") == "$directory" ]] || fail "The Worker mount point changed during setup."
    contents=$(find "$directory" -mindepth 1 -maxdepth 1 -print -quit) ||
        fail "Could not inspect the Worker data disk mount point."
    [[ -z $contents ]] || fail "The Worker data disk mount point must be an empty directory."
    if [[ $has_entry == true ]]; then
        mount -- "$directory"
    else
        mount -t "$fstype" -o nodev,nosuid,noexec -- "$volume" "$directory"
    fi
    mounted=$(findmnt --noheadings --raw --output 'MAJ:MIN' --mountpoint "$directory") ||
        fail "Could not verify the Worker data disk mount."
    [[ $mounted == "$volume_id" ]] || fail "The expected Azure LUN 0 volume is not mounted at the Worker path."
fi

if [[ $has_entry == false ]]; then
    target=${directory// /\\040}
    fsck_pass=0
    [[ $fstype != ext4 ]] || fsck_pass=2
    printf '\nUUID=%s\t%s\t%s\tdefaults,nofail,nodev,nosuid,noexec,x-systemd.device-timeout=30s\t0\t%s\n' \
        "$uuid" "$target" "$fstype" "$fsck_pass" >> "$fstab"
fi
