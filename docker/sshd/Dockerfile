# A plain OpenSSH server for trying the Hosts features: password and key sign-in, SFTP, forwarding (tunnels, jump hosts),
# and Ansible: python3 on every server, ansible-core to run playbooks from it as the control host, and a key of the dev
# user that every container of the image accepts, so one reaches the others without a password.
FROM alpine:3.22
RUN apk add --no-cache openssh-server openssh-sftp-server openssh-client bash python3 ansible-core \
 && ssh-keygen -A \
 && adduser -D -s /bin/bash dev && echo dev:dev | chpasswd \
 && sed -i -E '/^#?(PasswordAuthentication|AllowTcpForwarding|GatewayPorts|AuthorizedKeysFile|StrictModes)\b/d' /etc/ssh/sshd_config \
 && printf '%s\n' 'PasswordAuthentication yes' 'AllowTcpForwarding yes' 'GatewayPorts clientspecified' \
      'AuthorizedKeysFile /keys/authorized_keys .ssh/authorized_keys' 'StrictModes no' >> /etc/ssh/sshd_config \
 && mkdir -p /home/dev/.ssh && ssh-keygen -q -t ed25519 -N '' -C dev@lab -f /home/dev/.ssh/id_ed25519 \
 && cp /home/dev/.ssh/id_ed25519.pub /home/dev/.ssh/authorized_keys && chown -R dev:dev /home/dev/.ssh && chmod 700 /home/dev/.ssh \
 && mkdir -p /etc/ansible && printf '%s\n' '[defaults]' 'host_key_checking = False' 'interpreter_python = auto_silent' > /etc/ansible/ansible.cfg
EXPOSE 22
# The host key from /hostkeys when one is mounted (keys.ps1 makes it), so a rebuilt image keeps the key clients trusted.
CMD ["sh", "-c", "for k in /hostkeys/ssh_host_*_key; do [ -f \"$k\" ] && install -m 600 \"$k\" /etc/ssh/ && install -m 644 \"$k.pub\" /etc/ssh/; done; exec /usr/sbin/sshd -D -e"]
