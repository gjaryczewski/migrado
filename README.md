# migrado
One ETL migration tool supporting the process from source (client database extraction) to target, including a consistency report

## Custom sshd_config for user isolation (optionally)

In Docker Compose file, when configuring SFTP:

```yaml
     volumes:
      # Shared volumes for both users
      - ./sftp_data/export:/home/exporter/export
      - ./sftp_data/import:/home/exporter/import:ro
      - ./sftp_data/export:/home/importer/export:ro
      - ./sftp_data/import:/home/importer/import
      # Custom sshd_config for user isolation
      - ./sshd_config:/etc/ssh/sshd_config:ro
```

Create a sshd_config file in your project root to enforce directory permissions:

```
# Secure defaults
Protocol 2
HostKey /etc/ssh/ssh_host_ed25519_key
HostKey /etc/ssh/ssh_host_rsa_key

# Authentication
PermitRootLogin no
PasswordAuthentication yes
PubkeyAuthentication yes
ChallengeResponseAuthentication no
UsePAM yes

# Security
X11Forwarding no
PrintMotd no
AcceptEnv LANG LC_*

# SFTP subsystem
Subsystem sftp internal-sftp

# User restrictions
Match User exporter
    ChrootDirectory /home/exporter
    ForceCommand internal-sftp
    AllowTcpForwarding no

Match User importer
    ChrootDirectory /home/importer
    ForceCommand internal-sftp
    AllowTcpForwarding no
```