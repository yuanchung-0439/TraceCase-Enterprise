#!/bin/sh
# Makes certificates for trying out company signatures. They have no legal value.
# Usage: dev-signing.sh FOLDER [COMPANY NAME]
set -eu
umask 077
out=${1:?Name a folder}
company=${2:-示範股份有限公司}
mkdir -p "$out"
cd "$out"
if [ -e company.p12 ]; then echo "$out already has certificates. Nothing was changed."; exit 0; fi

# The name goes into the file, because LibreSSL on macOS ignores -subj when there is one.
config() {
  cat > ext.cnf <<C
[req]
distinguished_name = dn
prompt = no
string_mask = utf8only
[dn]
CN = $1
[root]
basicConstraints = critical, CA:true
keyUsage = critical, keyCertSign, cRLSign
subjectKeyIdentifier = hash
[company]
basicConstraints = critical, CA:false
keyUsage = critical, digitalSignature, nonRepudiation
[tsa]
basicConstraints = critical, CA:false
keyUsage = critical, digitalSignature, nonRepudiation
extendedKeyUsage = critical, timeStamping
C
}
config "TraceCase 測試根憑證"
openssl req -x509 -newkey rsa:3072 -nodes -sha256 -utf8 -days 1825 -config ext.cnf -extensions root \
  -keyout root.key -out root.pem 2>/dev/null
issue() {
  config "$2"
  openssl req -new -newkey rsa:3072 -nodes -sha256 -utf8 -config ext.cnf -keyout "$1.key" -out "$1.csr" 2>/dev/null
  openssl x509 -req -sha256 -days 365 -in "$1.csr" -CA root.pem -CAkey root.key -set_serial "0x$(openssl rand -hex 8)" \
    -extfile ext.cnf -extensions "$1" -out "$1.pem" 2>/dev/null
}
issue company "$company"
issue tsa "TraceCase 測試時間戳"
openssl pkcs12 -export -keypbe AES-256-CBC -certpbe AES-256-CBC -macalg sha256 -inkey company.key -in company.pem -passout pass: -out company.p12
# Nothing else can be issued in this name, and the company key exists only in company.p12.
rm -f root.key company.key company.pem ./*.csr ext.cnf
echo "Certificates for testing are in $out. Files signed with them have no legal value."
