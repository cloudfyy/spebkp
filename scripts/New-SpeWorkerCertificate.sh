#!/usr/bin/env bash
set -euo pipefail
umask 077

if [[ $# -lt 1 || $# -gt 2 || $EUID -ne 0 ]]; then
    echo "Usage (as root on the Hybrid Worker): New-SpeWorkerCertificate.sh <backup|restore> [validity-days]" >&2
    exit 2
fi

role=$1
case "$role" in
    backup|restore) ;;
    *) echo "Choose the backup or restore application." >&2; exit 2 ;;
esac
days=${2-90}
if [[ ! $days =~ ^[1-9][0-9]{0,2}$ ]] || (( days > 365 )); then
    echo "Certificate validity must be an integer from 1 to 365 days." >&2
    exit 2
fi

command -v openssl >/dev/null || { echo "Install OpenSSL on the Worker first." >&2; exit 1; }
worker_group=$(id -gn hweautomation) || { echo "Install the Hybrid Worker extension first." >&2; exit 1; }

config_dir=/etc/spe-backup
cert_dir=$config_dir/certificates
if [[ -L $config_dir || -L $cert_dir ]]; then
    echo "The Worker certificate directory must not traverse a symbolic link." >&2
    exit 1
fi
install -d -o root -g "$worker_group" -m 0750 -- "$config_dir" "$cert_dir"

bundle=$(mktemp -d -- "$cert_dir/spe-$role.XXXXXXXX")
key=$bundle/key.tmp
certificate=$bundle/certificate.tmp
pem=$bundle/spe-$role.pem
cer=$bundle/spe-$role.cer

cleanup() {
    local status=$?
    rm -f -- "$key" "$certificate"
    if (( status != 0 )); then
        rm -f -- "$pem" "$cer"
        rmdir -- "$bundle"
    fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

openssl genpkey -quiet -algorithm RSA -pkeyopt rsa_keygen_bits:3072 -out "$key"
openssl req -new -x509 -batch -config /dev/null -key "$key" -out "$certificate" \
    -sha256 -days "$days" -subj "/CN=spe-$role-worker" \
    -addext "basicConstraints=critical,CA:FALSE" \
    -addext "keyUsage=critical,digitalSignature" \
    -addext "extendedKeyUsage=clientAuth"
openssl x509 -in "$certificate" -outform DER -out "$cer"
cat -- "$certificate" "$key" > "$pem"
rm -- "$key" "$certificate"
chgrp -- "$worker_group" "$bundle" "$pem"
chmod 0640 -- "$pem"
chmod 0644 -- "$cer"
chmod 0750 -- "$bundle"

openssl x509 -inform DER -in "$cer" -noout -enddate -fingerprint -sha256
printf 'Keep on this Worker (SPE_%s_CERTIFICATE_PATH): %s\n' "${role^^}" "$pem"
printf 'Send only this public certificate to the SPE administrator: %s\n' "$cer"
