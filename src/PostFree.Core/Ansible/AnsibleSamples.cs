namespace PostFree.Core.Ansible;

/// <summary>
/// The Ansible pane's samples: two inventories (this computer, and the docker/sshd lab), three playbooks and a role, all safe to run
/// anywhere (they read facts and write under /tmp, no root). YAML files go out in the builder's own form, so the first edit doesn't
/// reformat them; their top comment (kept by the editors) says what they show.
/// </summary>
public static class AnsibleSamples
{
    /// <summary>The files by their path under ansible/ (playbooks first; the first one is opened after adding).</summary>
    public static IReadOnlyList<(string Path, string Text)> Files() =>
    [
        ("hello.yml", Playbook(Hello)),
        ("system-report.yml", Playbook(SystemReport)),
        ("demo-site.yml", Playbook(DemoSite)),
        ("inventory/local.yml", AnsibleInventory.Parse(LocalInventory).ToYaml()),
        ("inventory/docker-lab.yml", AnsibleInventory.Parse(LabInventory).ToYaml()),
        ("roles/demo/tasks/main.yml", Tasks(DemoTasks)),
        ("roles/demo/handlers/main.yml", Tasks(DemoHandlers)),
        ("roles/demo/defaults/main.yml", Vars(DemoDefaults)),
        ("roles/demo/templates/motd.j2", Motd),
    ];

    static string Playbook(string yaml) => AnsiblePlaybook.Parse(yaml).ToYaml();

    static string Tasks(string yaml)
    {
        var (tasks, header) = AnsibleTaskFile.Parse(yaml);
        return AnsibleTaskFile.ToYaml(tasks, header);
    }

    static string Vars(string yaml)
    {
        var (vars, header) = AnsibleVarsFile.Parse(yaml);
        return AnsibleVarsFile.ToYaml(vars, header);
    }

    const string Hello = """
        # The smallest useful playbook: is every host reachable, and what is it?
        # Run it with inventory/local.yml (this computer) or inventory/docker-lab.yml.
        - name: Say hello
          hosts: all
          gather_facts: true
          tasks:
            - name: Check the connection
              ansible.builtin.ping:
            - name: Introduce the host
              ansible.builtin.debug:
                msg: "{{ inventory_hostname }} runs {{ ansible_facts['distribution'] }} {{ ansible_facts['distribution_version'] }} ({{ ansible_facts['architecture'] }})"
        """;

    const string SystemReport = """
        # A short health report per host: uptime, memory, CPUs and the disk use of /.
        # Commands that only read are marked changed_when: false, so the recap shows nothing changed.
        - name: System report
          hosts: all
          gather_facts: true
          tasks:
            - name: Read the uptime
              ansible.builtin.command: uptime
              register: uptime
              changed_when: false
            - name: Read the disk use of /
              ansible.builtin.command: df -h /
              register: disk
              changed_when: false
            - name: Show the report
              ansible.builtin.debug:
                msg:
                  - "Uptime: {{ uptime.stdout }}"
                  - "Memory: {{ ansible_facts['memfree_mb'] }} MB free of {{ ansible_facts['memtotal_mb'] }} MB"
                  - "CPUs: {{ ansible_facts['processor_vcpus'] }}"
                  - "Disk: {{ disk.stdout_lines[-1] }}"
        """;

    const string DemoSite = """
        # The demo role (roles/demo): a folder, a templated file, a handler, a loop and a condition, all under /tmp.
        # Run it twice: the second run changes nothing (the tasks are idempotent). Tag "show" runs only the last two tasks.
        - name: Demo site
          hosts: all
          gather_facts: true
          vars:
            demo_owner: "{{ ansible_user_id }}"
          roles:
            - demo
          tasks:
            - name: Read what the role wrote
              ansible.builtin.command: cat {{ demo_dir }}/motd
              register: motd
              changed_when: false
              tags:
                - show
            - name: Show it
              ansible.builtin.debug:
                var: motd.stdout_lines
              tags:
                - show
        """;

    const string LocalInventory = """
        # This computer, without SSH. Use it from any control host that has Ansible (Linux, macOS, WSL,
        # or a saved host picked as the control host in the run tab).
        all:
          hosts:
            localhost:
              ansible_connection: local
              ansible_python_interpreter: "{{ ansible_playbook_python }}"
        """;

    const string LabInventory = """
        # The two servers of docker/sshd in the PostFree repo (docker compose -f docker/sshd/compose.yaml up -d --build).
        # Run with the "sshd" host as the control host (ansible-core is installed there): it reaches "internal"
        # over the lab network with the key the image gives the dev user.
        all:
          children:
            lab:
              hosts:
                sshd:
                  ansible_connection: local
                internal:
                  ansible_host: internal
              vars:
                ansible_user: dev
                ansible_python_interpreter: /usr/bin/python3
        """;

    const string DemoTasks = """
        # What the demo role does; the defaults (defaults/main.yml) say where.
        - name: Create the demo folder
          ansible.builtin.file:
            path: "{{ demo_dir }}"
            state: directory
            mode: "0755"
        - name: Write the message of the day
          ansible.builtin.template:
            src: motd.j2
            dest: "{{ demo_dir }}/motd"
            mode: "0644"
          notify: Report the change
        - name: Keep a line per host in the log
          ansible.builtin.lineinfile:
            path: "{{ demo_dir }}/runs.log"
            line: "{{ inventory_hostname }} ok"
            create: true
            mode: "0644"
        - name: Write one file per item
          ansible.builtin.copy:
            dest: "{{ demo_dir }}/{{ item }}.txt"
            content: "{{ item }}\n"
            mode: "0644"
          loop:
            - alpha
            - beta
        - name: Say so on Linux only
          ansible.builtin.debug:
            msg: "{{ inventory_hostname }} is a Linux host"
          when: ansible_facts['system'] == 'Linux'
        """;

    const string DemoHandlers = """
        # Runs once at the end of the play, and only when a task that notifies it changed something.
        - name: Report the change
          ansible.builtin.debug:
            msg: "The message of the day changed on {{ inventory_hostname }}"
        """;

    const string DemoDefaults = """
        # Lowest-priority variables: a play, an inventory or the run tab's extra vars override them.
        demo_dir: /tmp/postfree-demo
        demo_greeting: Hello from Ansible
        """;

    const string Motd = """
        {{ demo_greeting }}, {{ demo_owner | default(ansible_user_id) }}!
        Host: {{ inventory_hostname }} ({{ ansible_facts['distribution'] }} {{ ansible_facts['distribution_version'] }})
        Written by the PostFree demo role.

        """;
}
