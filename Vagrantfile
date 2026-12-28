# -*- mode: ruby -*-
# vi: set ft=ruby :

# Vagrantfile for agents-platform local k3s + Cilium cluster (T6.1).
# Default IP: 192.168.56.20 (VirtualBox host-only / libvirt private network).
# Kubeconfig is exported to .vagrant/kubeconfig (excluded from Git) with context "vagrant-k3s".

VAGRANT_NODE_IP   = ENV.fetch("VAGRANT_NODE_IP", "192.168.56.20")
VAGRANT_MEMORY_MB = ENV.fetch("VAGRANT_MEMORY_MB", "4096").to_i
VAGRANT_CPUS      = ENV.fetch("VAGRANT_CPUS", "2").to_i
K3S_VERSION       = ENV.fetch("K3S_VERSION", "v1.31.4+k3s1")
CILIUM_VERSION    = ENV.fetch("CILIUM_VERSION", "1.16.5")
CILIUM_CLI_VER    = ENV.fetch("CILIUM_CLI_VERSION", "v0.16.22")

Vagrant.configure("2") do |config|
  config.vm.box = ENV.fetch("VAGRANT_BOX", "bento/ubuntu-24.04")
  config.vm.hostname = "agents-k3s"

  config.vm.network "private_network", ip: VAGRANT_NODE_IP
  # Forward k3s Kubernetes API port to host loopback for convenient kubectl access.
  config.vm.network "forwarded_port", guest: 6443, host: 16443, host_ip: "127.0.0.1", auto_correct: true

  config.vm.synced_folder ".", "/vagrant", disabled: false

  config.vm.provider "virtualbox" do |vb|
    vb.name = "agents-platform-k3s"
    vb.memory = VAGRANT_MEMORY_MB
    vb.cpus = VAGRANT_CPUS
    vb.customize ["modifyvm", :id, "--natdnshostresolver1", "on"]
  end

  config.vm.provider "libvirt" do |lv|
    lv.memory = VAGRANT_MEMORY_MB
    lv.cpus = VAGRANT_CPUS
  end

  config.vm.provider "hyperv" do |hv|
    hv.vmname = "agents-platform-k3s"
    hv.memory = VAGRANT_MEMORY_MB
    hv.cpus = VAGRANT_CPUS
  end

  config.vm.provision "shell",
    path: "infra/vagrant/provision-k3s-cilium.sh",
    env: {
      "NODE_IP"            => VAGRANT_NODE_IP,
      "K3S_VERSION"        => K3S_VERSION,
      "CILIUM_VERSION"     => CILIUM_VERSION,
      "CILIUM_CLI_VERSION" => CILIUM_CLI_VER
    }
end
