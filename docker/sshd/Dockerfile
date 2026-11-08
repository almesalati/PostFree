# A plain OpenSSH server for trying the Hosts features: password and key sign-in, SFTP, forwarding (tunnels, jump hosts).
FROM alpine:3.22
RUN apk add --no-cache openssh-server openssh-sftp-server bash \
 && ssh-keygen -A \
 && adduser -D -s /bin/bash dev && echo dev:dev | chpasswd \
 && sed -i -E '/^#?(PasswordAuthentication|AllowTcpForwarding|GatewayPorts|AuthorizedKeysFile|StrictModes)\b/d' /etc/ssh/sshd_config \
 && printf '%s\n' 'PasswordAuthentication yes' 'AllowTcpForwarding yes' 'GatewayPorts clientspecified' \
      'AuthorizedKeysFile /keys/authorized_keys .ssh/authorized_keys' 'StrictModes no' >> /etc/ssh/sshd_config
EXPOSE 22
CMD ["/usr/sbin/sshd", "-D", "-e"]
