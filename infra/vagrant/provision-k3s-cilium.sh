#!/usr/bin/env bash
set -euo pipefail

NODE_IP="${NODE_IP:-192.168.56.20}"
K3S_VERSION="${K3S_VERSION:-v1.31.4+k3s1}"
CILIUM_VERSION="${CILIUM_VERSION:-1.16.5}"
CILIUM_CLI_VERSION="${CILIUM_CLI_VERSION:-v0.16.22}"

echo "[k3s-cilium] Provisioning k3s (${K3S_VERSION}) without Flannel + Cilium (${CILIUM_VERSION}) on ${NODE_IP}..."

export DEBIAN_FRONTEND=noninteractive
apt-get update -y
apt-get install -y --no-install-recommends ca-certificates curl jq

# Ensure BPF filesystem is mounted for Cilium eBPF datapath.
if ! mount | grep -q '/sys/fs/bpf'; then
  mount bpffs /sys/fs/bpf -t bpf
  if ! grep -q '/sys/fs/bpf' /etc/fstab; then
    echo 'bpffs /sys/fs/bpf bpf defaults 0 0' >> /etc/fstab
  fi
fi

# Install k3s with Flannel and built-in kube-router network policy disabled so Cilium owns CNI & policies.
if ! command -v k3s >/dev/null 2>&1; then
  curl -sfL https://get.k3s.io | \
    INSTALL_K3S_VERSION="${K3S_VERSION}" \
    INSTALL_K3S_EXEC="server \
      --node-ip=${NODE_IP} \
      --advertise-address=${NODE_IP} \
      --tls-san=${NODE_IP} \
      --tls-san=127.0.0.1 \
      --flannel-backend=none \
      --disable-network-policy \
      --disable=traefik \
      --write-kubeconfig-mode=0640" \
    sh -
fi

export KUBECONFIG=/etc/rancher/k3s/k3s.yaml

echo "[k3s-cilium] Waiting for k3s API server..."
for _ in $(seq 1 60); do
  if kubectl get --raw='/readyz' >/dev/null 2>&1; then
    break
  fi
  sleep 2
done

# Install Cilium CLI with SHA-256 checksum verification.
ARCH="$(dpkg --print-architecture)"
case "${ARCH}" in
  amd64|arm64) ;;
  *) echo "Unsupported architecture: ${ARCH}" >&2; exit 1 ;;
esac

if ! command -v cilium >/dev/null 2>&1; then
  TMP_DIR="$(mktemp -d)"
  trap 'rm -rf "${TMP_DIR}"' EXIT
  TARBALL="cilium-linux-${ARCH}.tar.gz"
  BASE_URL="https://github.com/cilium/cilium-cli/releases/download/${CILIUM_CLI_VERSION}"
  curl -fsSL -o "${TMP_DIR}/${TARBALL}" "${BASE_URL}/${TARBALL}"
  curl -fsSL -o "${TMP_DIR}/${TARBALL}.sha256sum" "${BASE_URL}/${TARBALL}.sha256sum"
  (cd "${TMP_DIR}" && sha256sum --check "${TARBALL}.sha256sum")
  tar -xzf "${TMP_DIR}/${TARBALL}" -C /usr/local/bin
  chmod 0755 /usr/local/bin/cilium
fi

# Install or verify Cilium CNI.
if ! kubectl -n kube-system get daemonset cilium >/dev/null 2>&1; then
  echo "[k3s-cilium] Installing Cilium ${CILIUM_VERSION}..."
  cilium install \
    --version "${CILIUM_VERSION}" \
    --set operator.replicas=1 \
    --set ipam.mode=kubernetes \
    --set bpf.masquerade=true
fi

echo "[k3s-cilium] Waiting for Cilium and node readiness..."
cilium status --wait --wait-duration=5m
kubectl wait --for=condition=Ready nodes --all --timeout=180s

# Export host-usable kubeconfig with context named "vagrant-k3s" into .vagrant/kubeconfig (gitignored).
mkdir -p /vagrant/.vagrant
sed \
  -e "s|https://127.0.0.1:6443|https://${NODE_IP}:6443|g" \
  -e "s|name: default|name: vagrant-k3s|g" \
  -e "s|cluster: default|cluster: vagrant-k3s|g" \
  -e "s|user: default|user: vagrant-k3s|g" \
  -e "s|current-context: default|current-context: vagrant-k3s|g" \
  /etc/rancher/k3s/k3s.yaml > /vagrant/.vagrant/kubeconfig
chmod 0600 /vagrant/.vagrant/kubeconfig

echo "[k3s-cilium] Ready! Nodes:"
kubectl get nodes -o wide
