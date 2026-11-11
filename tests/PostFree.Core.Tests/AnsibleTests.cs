using PostFree.Core.Ansible;
using PostFree.Core.Infra;
using PostFree.Core.Storage;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace PostFree.Core.Tests;

/// <summary>
/// Ansible: playbook, inventory and role YAML round trips and the pinned on-disk format, the module catalog and validation, the run
/// command line (no secrets in arguments, WSL paths) and the results parsed from captured ansible-playbook output.
/// </summary>
public sealed class AnsibleTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "pf-ansible-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    static string Lf(string s) => s.ReplaceLineEndings("\n");

    const string Site = """
        # Web servers
        # Run: ansible-playbook -i inventory/prod.yml site.yml
        ---
        - name: Configure web servers
          hosts: webservers
          become: true
          serial: 2
          vars:
            http_port: 8080
            app_user: deploy
            greeting: "{{ app_user }} says hi"
            packages: [nginx, git]
            limits:
              nofile: 65536
          vars_files:
            - vars/common.yml
          roles:
            - common
            - role: monitoring
              tags: monitoring
          pre_tasks:
            - name: Update apt cache
              ansible.builtin.apt:
                update_cache: true
                cache_valid_time: 3600
          tasks:
            - name: Install packages
              ansible.builtin.apt:
                name: "{{ packages }}"
                state: present
              notify: restart nginx
              tags:
                - packages
                - web
            - name: Write the config
              ansible.builtin.template:
                src: nginx.conf.j2
                dest: /etc/nginx/nginx.conf
                mode: "0644"
              when:
                - ansible_os_family == "Debian"
                - http_port | int > 0
              notify:
                - restart nginx
            - name: Show the release
              ansible.builtin.command: cat /etc/os-release
              args:
                chdir: /etc
              register: release
              changed_when: false
            - name: Deploy
              block:
                - name: Copy the motd
                  ansible.builtin.copy:
                    content: |
                      Welcome to {{ inventory_hostname }}
                      Managed by Ansible
                    dest: /etc/motd
              rescue:
                - name: Say so
                  ansible.builtin.debug:
                    msg: 'Deploy failed: {{ release.rc }}'
              always:
                - ansible.builtin.debug:
                    var: release.stdout_lines
              become_user: root
          handlers:
            - name: restart nginx
              ansible.builtin.service:
                name: nginx
                state: restarted
              listen: web restart
        - ansible.builtin.import_playbook: db.yml

        """;

    [Fact]
    public void A_playbook_reads_into_the_model_and_writes_back_byte_for_byte()
    {
        var book = AnsiblePlaybook.Parse(Lf(Site));
        Assert.Equal(Lf(Site), book.ToYaml());

        Assert.Equal(2, book.Plays.Count);
        var play = book.Plays[0];
        Assert.Equal(("Configure web servers", "webservers"), (play.Name, play.Hosts));
        Assert.Equal(["common", "monitoring"], play.RoleNames);
        Assert.Equal(["vars/common.yml"], play.VarsFiles);
        Assert.Equal("2", play.GetString("serial")); // a key the builder doesn't know survives
        Assert.Equal("db.yml", book.Plays[1].ImportPlaybook);
        Assert.Equal([1, 4, 0, 1], AnsiblePlay.Sections.Select(s => play.Section(s).Count));

        var install = play.Tasks[0];
        Assert.Equal("ansible.builtin.apt", install.Module);
        Assert.Equal("{{ packages }}", AnsibleYaml.Scalar(install.GetArg("name")));
        Assert.Equal(["packages", "web"], install.GetList("tags"));
        Assert.Equal(["restart nginx"], install.GetList("notify"));

        var release = play.Tasks[2]; // free-form command plus args:
        Assert.Equal("cat /etc/os-release", AnsibleYaml.Scalar(release.GetArg("cmd", "cmd")));
        Assert.Equal("/etc", AnsibleYaml.Scalar(release.GetArg("chdir", "cmd")));

        var deploy = play.Tasks[3];
        Assert.True(deploy.IsBlock);
        Assert.Null(deploy.Module);
        Assert.Equal([1, 1, 1], new[] { deploy.Block.Count, deploy.Rescue.Count, deploy.Always.Count });
        Assert.Equal("Welcome to {{ inventory_hostname }}\nManaged by Ansible\n", AnsibleYaml.Scalar(deploy.Block[0].GetArg("content")));

        // Editing keeps the file's key order and puts new keys where Ansible's docs do.
        release.SetString("when", "release_check | bool");
        release.SetArg("chdir", null, "cmd"); // the last args: entry goes, and args: with it
        release.SetArg("cmd", AnsibleYaml.Str("cat /etc/hostname"), "cmd");
        Assert.Equal(["name", "ansible.builtin.command", "when", "register", "changed_when"], release.Entries.Select(e => e.Key));
        Assert.Contains("      ansible.builtin.command: cat /etc/hostname\n      when: release_check | bool\n      register: release\n", book.ToYaml());

        var again = AnsiblePlaybook.Parse(book.ToYaml());
        Assert.Equal(book.ToYaml(), again.ToYaml());
    }

    [Fact]
    public void The_builder_writes_a_pinned_lf_file_through_the_store()
    {
        var book = new AnsiblePlaybook();
        var play = AnsiblePlay.New("Web", "webservers");
        play.SetPlain("become", "true");
        play.EnsureVars().Add("http_port", AnsibleYaml.Plain("8080"));
        play.EnsureVars().Add("motd", AnsibleYaml.Str("Hello {{ inventory_hostname }}\nfrom PostFree\n"));
        var apt = AnsibleTask.New("ansible.builtin.apt", "Install nginx");
        apt.SetArg("name", AnsibleYaml.Str("nginx"));
        apt.SetArg("state", AnsibleYaml.Str("present"));
        apt.SetList("notify", ["restart nginx"]);
        var shell = AnsibleTask.New("ansible.builtin.shell", "Greet", freeForm: true);
        shell.SetArg("cmd", AnsibleYaml.Str("echo \"{{ http_port }}\""), "cmd");
        shell.SetString("when", "http_port is defined");
        shell.SetList("tags", ["greet", "yes"]);
        var block = AnsibleTask.NewBlock("Guarded");
        block.Block.Add(AnsibleTask.New("ansible.builtin.ping"));
        block.Rescue.Add(AnsibleTask.New("ansible.builtin.fail", "Stop").Also(t => t.SetArg("msg", AnsibleYaml.Str("{{ ansible_failed_result.msg }}"))));
        play.Tasks.AddRange([apt, shell, block]);
        var handler = AnsibleTask.New("ansible.builtin.service", "restart nginx");
        handler.SetArg("name", AnsibleYaml.Str("nginx"));
        handler.SetArg("state", AnsibleYaml.Str("restarted"));
        play.Handlers.Add(handler);
        book.Plays.Add(play);

        var store = new WorkspaceStore(Directory.CreateDirectory(_root).FullName);
        List<string> written = [];
        store.Mutated += (_, path, _) => written.Add(store.AnsibleRelativePath(path));
        store.SaveAnsible("site.yml", book.ToYaml());
        store.SaveAnsible("site.yml", book.ToYaml()); // unchanged bytes: not written again
        Assert.Equal(["site.yml"], written);

        var bytes = File.ReadAllBytes(Path.Combine(_root, "ansible", "site.yml"));
        Assert.NotEqual(0xEF, bytes[0]); // no BOM
        Assert.DoesNotContain((byte)'\r', bytes);
        Assert.Equal(Lf("""
            ---
            - name: Web
              hosts: webservers
              become: true
              vars:
                http_port: 8080
                motd: |
                  Hello {{ inventory_hostname }}
                  from PostFree
              tasks:
                - name: Install nginx
                  ansible.builtin.apt:
                    name: nginx
                    state: present
                  notify: restart nginx
                - name: Greet
                  ansible.builtin.shell: echo "{{ http_port }}"
                  when: http_port is defined
                  tags:
                    - greet
                    - "yes"
                - name: Guarded
                  block:
                    - ansible.builtin.ping: {}
                  rescue:
                    - name: Stop
                      ansible.builtin.fail:
                        msg: "{{ ansible_failed_result.msg }}"
              handlers:
                - name: restart nginx
                  ansible.builtin.service:
                    name: nginx
                    state: restarted

            """), System.Text.Encoding.UTF8.GetString(bytes));

        Assert.Equal([new AnsibleFile("site.yml", AnsibleFileKind.Playbook)], store.LoadAnsible());
        Assert.Equal(book.ToYaml(), AnsiblePlaybook.Parse(store.ReadAnsible("site.yml")).ToYaml());
        Assert.Throws<ArgumentException>(() => store.AnsibleFullPath("../escape.yml"));
    }

    [Fact]
    public void Playbooks_in_folders_are_listed_but_not_ansibles_own_folders_or_vars_files()
    {
        var store = new WorkspaceStore(Directory.CreateDirectory(_root).FullName);
        const string play = "---\n# deploy\n- hosts: all\n  tasks: []\n";
        store.SaveAnsible("site.yml", play);
        store.SaveAnsible("web/deploy.yml", play);
        store.SaveAnsible("web/prod/rollout.yaml", play);
        store.SaveAnsible("web/settings.yml", "port: 8080\n"); // a vars file beside them: a mapping, not plays
        store.SaveAnsible("web/group_vars/all.yml", "- not: scanned\n");
        store.SaveAnsible("group_vars/all.yml", "- not: a playbook\n");
        store.SaveAnsible("roles/nginx/tasks/main.yml", "- name: t\n  ansible.builtin.ping:\n");
        store.CreateAnsibleFolder("drafts");

        var files = store.LoadAnsible();
        Assert.Equal(["drafts", "web", "web/prod"], files.Where(f => f.Kind == AnsibleFileKind.PlaybookFolder).Select(f => f.Path));
        Assert.Equal(["site.yml", "web/deploy.yml", "web/prod/rollout.yaml"], files.Where(f => f.Kind == AnsibleFileKind.Playbook).Select(f => f.Path));
        var rollout = files.Single(f => f.Name == "rollout");
        Assert.Equal(("web/prod", "prod"), (rollout.Folder, files.Single(f => f.Path == "web/prod").Name));
        Assert.True(WorkspaceStore.IsReservedAnsibleDir("Group_Vars"));

        // A folder moves with its playbooks.
        store.MoveAnsible("web", "apps/web");
        Assert.Contains(new AnsibleFile("apps/web/prod/rollout.yaml", AnsibleFileKind.Playbook), store.LoadAnsible());
    }

    [Fact]
    public void Inventories_and_roles_round_trip_and_hosts_import_from_the_infrastructure_inventory()
    {
        const string prod = """
            ---
            all:
              vars:
                ansible_user: deploy
              children:
                webservers:
                  hosts:
                    web1:
                      ansible_host: 10.0.0.11
                    web2:
                dbservers:
                  hosts:
                    db1:
                      ansible_host: 10.0.0.21
                      ansible_port: 2222
                  vars:
                    pg_version: 16

            """;
        var inv = AnsibleInventory.Parse(Lf(prod));
        Assert.Equal(Lf(prod), inv.ToYaml());
        Assert.Equal(["web1", "web2", "db1"], inv.HostNames());
        Assert.Equal(["webservers", "dbservers"], inv.GroupNames());
        Assert.Equal(["ansible_user", "ansible_host", "pg_version", "ansible_port"], inv.VarNames());

        var infra = new InfraInventory();
        infra.Items.Add(new SystemItem { Name = "App VM 1", Kind = SystemKind.Vm, Ips = ["10.0.1.5"], Tags = ["prod", "web-tier"] });
        infra.Items.Add(new SystemItem { Name = "No IP", Kind = SystemKind.Host });
        infra.Items.Add(new HardwareItem { Name = "Core Switch", Kind = HardwareKind.Switch, Nics = [new() { Name = "mgmt", Ip = "10.0.0.2" }] });
        var hosts = new InfraInventorySource(infra).Hosts();
        Assert.Equal(["app-vm-1", "core-switch"], hosts.Select(h => h.Name));
        Assert.Equal(["vms", "prod", "web_tier"], hosts[0].Groups);
        Assert.Equal(2, AnsibleInventoryMerge.Merge(inv, hosts, inv.AllGroups().First(g => g.Name == "webservers")));
        Assert.Equal(0, AnsibleInventoryMerge.Merge(inv, hosts, inv.AllGroups().First(g => g.Name == "webservers"))); // already there
        Assert.Contains("        app-vm-1:\n          ansible_host: 10.0.1.5\n", inv.ToYaml());
        Assert.Equal(4, AnsibleInventoryMerge.Merge(inv, hosts)); // into their own groups, made under all
        Assert.Contains("prod", inv.GroupNames());

        var store = new WorkspaceStore(Directory.CreateDirectory(_root).FullName);
        var role = new AnsibleRole("web");
        role.Tasks.Add(AnsibleTask.New("ansible.builtin.template", "Config").Also(t => t.SetArg("src", AnsibleYaml.Str("site.conf.j2"))));
        role.Defaults.Add("web_port", AnsibleYaml.Plain("80"));
        store.SaveRole(role);
        store.SaveAnsible("roles/web/templates/site.conf.j2", "listen {{ web_port }};\n");
        Assert.Equal(Lf("---\nweb_port: 80\n"), store.ReadAnsible("roles/web/defaults/main.yml"));
        Assert.False(store.AnsibleExists("roles/web/handlers/main.yml")); // nothing to write
        var read = store.LoadRole("web");
        Assert.Equal("Config", read.Tasks.Single().Name);
        Assert.Equal(["site.conf.j2"], read.Templates);
        Assert.Contains(new AnsibleFile("roles/web", AnsibleFileKind.Role), store.LoadAnsible());
        store.MoveAnsible("roles/web", "roles/nginx");
        Assert.Equal("nginx", store.LoadAnsible().Single().Name);
    }

    [Fact]
    public void The_catalog_has_typed_schemas_and_fuzzy_search()
    {
        string[] required =
        [
            "package", "apt", "dnf", "yum", "pip", "service", "systemd_service", "copy", "template", "file", "lineinfile", "blockinfile", "replace",
            "user", "group", "authorized_key", "command", "shell", "script", "raw", "git", "get_url", "unarchive", "cron", "mount", "sysctl", "hostname",
            "timezone", "reboot", "wait_for", "uri", "debug", "set_fact", "assert", "fail", "include_tasks", "import_tasks", "include_role", "ufw",
            "firewalld", "community.docker.docker_container", "community.docker.docker_image",
        ];
        foreach (var name in required) Assert.True(ModuleCatalog.Find(name) is not null, $"{name} is in the catalog");
        Assert.Same(ModuleCatalog.Find("ansible.builtin.copy"), ModuleCatalog.Find("copy"));
        Assert.Same(ModuleCatalog.Find("ansible.builtin.copy"), ModuleCatalog.Find("ansible.legacy.copy"));
        Assert.Equal("ansible.builtin.systemd_service", ModuleCatalog.Find("systemd")!.Name);
        Assert.Null(ModuleCatalog.Find("my.collection.thing"));

        foreach (var m in ModuleCatalog.All)
        {
            Assert.Matches(@"^[a-z_]+\.[a-z_]+\.[a-z_]+$", m.Name);
            Assert.NotEmpty(m.Summary);
            Assert.All(m.Params, p => Assert.False(string.IsNullOrWhiteSpace(p.Help), $"{m.Name}.{p.Name} has help"));
            Assert.All(m.Params.Where(p => p.Type == ParamType.Choice), p => Assert.NotEmpty(p.Choices));
            Assert.Equal(m.Params.Count, m.Params.Select(p => p.Name).Distinct().Count());
            if (m.FreeForm is { } ff) Assert.NotNull(m.Param(ff));
        }
        Assert.Equal("ansible.builtin.lineinfile", ModuleCatalog.Search("lineinf")[0].Name);
        Assert.Contains(ModuleCatalog.Search("docker").Take(2), m => m.Name == "community.docker.docker_container");
        Assert.Equal(ModuleCatalog.All.Count, ModuleCatalog.Search("").Count);
    }

    [Fact]
    public void Validation_reports_missing_arguments_unknown_modules_lost_notifies_and_undefined_variables()
    {
        var book = AnsiblePlaybook.Parse(Lf("""
            ---
            - name: Checks
              vars:
                port: 80
              tasks:
                - name: No dest
                  ansible.builtin.copy:
                    src: a.txt
                    mode: "0644"
                    bogus: 1
                - name: Typed
                  ansible.builtin.service:
                    name: nginx
                    enabled: sometimes
                    state: "{{ wanted_state }}"
                  notify: reload it
                - name: Custom
                  my.collection.thing:
                    x: 1
                - name: Uses vars
                  ansible.builtin.debug:
                    msg: "{{ port }} {{ missing_var }} {{ ansible_hostname }} {{ item }} {{ result.stdout }} {{ maybe.x | default('') }}"
                  register: result
                  loop: "{{ hosts_list | default([]) }}"
                  when: other_var is defined and port > 0
                - name: Nothing
                  when: true
            """));
        var issues = AnsibleValidator.Validate(book, new AnsibleContext { InventoryVars = new HashSet<string> { "hosts_list" } });
        string[] messages = [.. issues.Select(i => $"{(i.IsError ? "E" : "W")} {i.Message}")];
        Assert.Contains("E The play has no hosts: set a host pattern (all, webservers, web1:web2).", messages);
        Assert.Contains("E copy: 'dest' is required.", messages);
        Assert.Contains("W copy: 'bogus' isn't one of its arguments.", messages);
        Assert.Contains("E service: enabled expects true or false.", messages);
        Assert.Contains("W Notifies 'reload it', but no handler has that name (or listens to it).", messages);
        Assert.Contains("W Module 'my.collection.thing' isn't in the catalog, so its arguments aren't checked.", messages);
        Assert.Contains("E No module: pick what the task does.", messages);
        Assert.Contains(messages, m => m.Contains("'missing_var' isn't defined", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.Contains("'wanted_state' isn't defined", StringComparison.Ordinal));
        Assert.DoesNotContain(messages, m => m.Contains("'other_var'", StringComparison.Ordinal) || m.Contains("'maybe'", StringComparison.Ordinal)); // guarded
        Assert.DoesNotContain(messages, m => m.Contains("'port'", StringComparison.Ordinal) || m.Contains("'result'", StringComparison.Ordinal)
            || m.Contains("'item'", StringComparison.Ordinal) || m.Contains("'ansible_hostname'", StringComparison.Ordinal) || m.Contains("hosts_list", StringComparison.Ordinal));
        Assert.All(issues.Where(i => i.Task is not null), i => Assert.Contains(i.Task!, book.Plays[0].Tasks));

        Assert.Equal(["users", "x"], AnsibleVariables.InTemplate("{% for u in users %}{{ u.name | upper }}{% endfor %}{{ x + 1 }}{{ lookup('env', 'HOME') }}"));
        Assert.Equal(["c"], AnsibleVariables.InExpression("a is not defined or ('b' in c) and true"));
    }

    [Fact]
    public void Free_form_text_reads_as_yaml_and_shows_back_the_same()
    {
        foreach (var text in new[] { "8080", "\"8080\"", "plain text", "[a, b]", "{k: v}", "\"{{ x }}\"", "yes", "line 1\nline 2" })
            Assert.Equal(text, AnsibleYaml.ToText(AnsibleYaml.FromText(text)));
        Assert.Equal("[a, b]", AnsibleYaml.ToText(AnsibleYaml.FromText("- a\n- b"))); // block YAML reads, short ones show as flow
        Assert.Equal("{k: 1, m: [2]}", AnsibleYaml.ToText(AnsibleYaml.FromText("k: 1\nm: [2]")));
        Assert.Equal(YamlDotNet.Core.ScalarStyle.DoubleQuoted, ScalarStyleOf("{{ x }}")); // an unquoted Jinja value is a string
        Assert.Equal(YamlDotNet.Core.ScalarStyle.Plain, ScalarStyleOf("8080"));
        Assert.IsType<YamlScalarNode>(AnsibleYaml.FromText("a: b")); // one line: a string, not a mapping
        Assert.Null(AnsibleYaml.FromText("  "));
        Assert.ThrowsAny<YamlException>(() => AnsiblePlaybook.Parse("- name: [unclosed"));
        Assert.Throws<InvalidDataException>(() => AnsiblePlaybook.Parse("name: not a list"));

        static YamlDotNet.Core.ScalarStyle ScalarStyleOf(string text) => ((YamlScalarNode)AnsibleYaml.FromText(text)!).Style;
    }

    [Fact]
    public void The_run_script_keeps_secrets_off_the_command_line()
    {
        var request = new AnsibleRunRequest
        {
            ProjectDir = @"C:\Work\My Space\ansible", Playbook = "site.yml", Inventory = "inventory/prod.yml", Limit = "web1", Tags = "web,db",
            SkipTags = "slow", Check = true, Verbosity = 2, ExtraVars = "app_version=1.2\nnote=it's here", BecomePassword = "s3cr3t'\"$(rm -rf /)", VaultPassword = "v@ult pass",
        };
        Assert.Equal(["site.yml", "-i", "inventory/prod.yml", "--limit", "web1", "--tags", "web,db", "--skip-tags", "slow", "--check", "--diff", "-vv"],
            AnsibleCommandLine.Arguments(request));

        var (script, stdin) = AnsibleCommandLine.Build(request, p => AnsibleCommandLine.ToWslPath(p)!);
        Assert.DoesNotContain("s3cr3t", script);
        Assert.DoesNotContain("v@ult", script);
        Assert.DoesNotContain("app_version", script);
        Assert.StartsWith("cd '/mnt/c/Work/My Space/ansible' || exit 2\n", script);
        Assert.Contains("export ANSIBLE_ROLES_PATH='/mnt/c/Work/My Space/ansible/roles'\n", script);
        Assert.Contains("ansible-playbook site.yml -i inventory/prod.yml --limit web1 --tags web,db --skip-tags slow --check --diff -vv -e \"@$pf_d/extra.json\" -e \"@$pf_d/become.json\" --vault-password-file \"$pf_d/vault\"\n", script);
        Assert.Equal(["{\"app_version\":\"1.2\",\"note\":\"it\\u0027s here\"}", "{\"ansible_become_password\":\"s3cr3t\\u0027\\u0022$(rm -rf /)\"}", "v@ult pass", ""], stdin.Split('\n'));
        Assert.Throws<FormatException>(() => AnsibleCommandLine.Build(request with { VaultPassword = "a\nb" }, p => p));

        Assert.Equal("{\"port\":8080,\"debug\":true,\"names\":[\"a\",\"b\"]}", AnsibleCommandLine.ExtraVarsJson("port: 8080\ndebug: true\nnames: [a, b]"));
        Assert.Equal("{\"url\":\"http://x:1/?a=b\"}", AnsibleCommandLine.ExtraVarsJson("{\"url\": \"http://x:1/?a=b\"}"));
        Assert.Throws<FormatException>(() => AnsibleCommandLine.ExtraVarsJson("- not\n- a mapping"));

        Assert.Equal("'it'\\''s'", AnsibleCommandLine.Quote("it's"));
        Assert.Equal("/mnt/d/a/b", AnsibleCommandLine.ToWslPath(@"D:\a\b"));
        Assert.Equal("/mnt/c", AnsibleCommandLine.ToWslPath("C:"));
        Assert.Equal("/home/me/ws", AnsibleCommandLine.ToWslPath(@"\\wsl$\Ubuntu\home\me\ws"));
        Assert.Equal("/home/me", AnsibleCommandLine.ToWslPath(@"\\wsl.localhost\Debian\home\me"));
        Assert.Null(AnsibleCommandLine.ToWslPath(@"\\server\share\ws"));

        var wsl = WslAnsibleRunner.Command("Ubuntu-24.04", Convert.ToBase64String("echo hi"u8.ToArray()));
        Assert.Equal(["-d", "Ubuntu-24.04", "-e", "sh", "-c"], wsl.Take(5));
        Assert.DoesNotContain('"', wsl[5]);
        Assert.DoesNotContain('\'', wsl[5]);
    }

    /// <summary>
    /// The local runner end to end with a stand-in ansible-playbook (a shell script first on PATH): the secrets arrive in the files
    /// the arguments name, the output streams, and a cancel stops it. Skipped where no POSIX sh is on PATH (Windows without Git).
    /// </summary>
    [Fact]
    public async Task The_local_runner_hands_secrets_over_stdin_streams_output_and_cancels()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() && AnsibleShellRunner.OnPath("sh") is null, "No POSIX sh on PATH");
        var bin = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(_root, "project")).FullName;
        var fake = Path.Combine(bin, "ansible-playbook");
        File.WriteAllText(fake, Lf("""
            #!/bin/sh
            if [ "$1" = "--version" ]; then echo "ansible-playbook [core 2.17.0]"; exit 0; fi
            echo "args: $*"
            echo "roles: $ANSIBLE_ROLES_PATH nocolor: $ANSIBLE_NOCOLOR"
            prev=
            for a in "$@"; do
              case "$a" in @*) echo "extra: $(cat "${a#@}")";; esac
              if [ "$prev" = "--vault-password-file" ]; then echo "vault: $(cat "$a")"; fi
              prev=$a
            done
            if [ "$1" = "slow.yml" ]; then sleep 30; fi
            echo "PLAY [web] ****"
            echo "TASK [ping] ****"
            echo "ok: [web1]"
            echo "PLAY RECAP ****"
            echo "web1 : ok=1 changed=0 unreachable=0 failed=0 skipped=0 rescued=0 ignored=0"
            """));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var path = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + path);
        try
        {
            var runner = new LocalAnsibleRunner();
            var probe = await runner.ProbeAsync(TestContext.Current.CancellationToken);
            Assert.True(probe.Available, probe.Summary);
            Assert.Equal("ansible-playbook [core 2.17.0]", probe.Summary);

            List<string> lines = [];
            var request = new AnsibleRunRequest { ProjectDir = project, Playbook = "site.yml", Limit = "web1", BecomePassword = "p@ss 'word'", VaultPassword = "v4ult", ExtraVars = "x: 1" };
            var code = await runner.RunAsync(request, l => { lock (lines) lines.Add(l); }, TestContext.Current.CancellationToken);
            Assert.Equal(0, code);
            Assert.Contains("args: site.yml --limit web1 -e @", lines.First(l => l.StartsWith("args:", StringComparison.Ordinal)));
            Assert.Contains("extra: {\"x\":1}", lines);
            Assert.Contains("extra: {\"ansible_become_password\":\"p@ss \\u0027word\\u0027\"}", lines);
            Assert.Contains("vault: v4ult", lines);
            Assert.Contains(lines, l => l.StartsWith("roles: ", StringComparison.Ordinal) && l.EndsWith("roles nocolor: 1", StringComparison.Ordinal));
            Assert.DoesNotContain(lines, l => l.StartsWith("@@postfree", StringComparison.Ordinal));
            var result = AnsibleRunResult.Parse(lines);
            Assert.Equal(AnsibleHostStatus.Ok, result.Tasks.Single().Hosts["web1"]);

            using var cts = new CancellationTokenSource();
            var slow = runner.RunAsync(request with { Playbook = "slow.yml" }, _ => cts.CancelAfter(500), cts.Token);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => slow);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"cancel took {watch.Elapsed}");
        }
        finally { Environment.SetEnvironmentVariable("PATH", path); }
    }

    /// <summary>What the builder does per edit (render the YAML, validate) and per open (parse), on a 1,000-task playbook.</summary>
    [Fact(Explicit = true)]
    public void Large_playbook_timings()
    {
        var book = new AnsiblePlaybook();
        var play = AnsiblePlay.New("Big", "all");
        for (var i = 0; i < 1000; i++)
        {
            var t = AnsibleTask.New("ansible.builtin.copy", $"Copy {i}");
            t.SetArg("src", AnsibleYaml.Str($"files/f{i}.conf"));
            t.SetArg("dest", AnsibleYaml.Str($"/etc/app/{{{{ app_dir }}}}/f{i}.conf"));
            t.SetArg("mode", AnsibleYaml.Str("0644"));
            t.SetList("notify", ["restart app"]);
            t.SetString("when", "ansible_os_family == \"Debian\"");
            play.Tasks.Add(t);
        }
        play.Handlers.Add(AnsibleTask.New("ansible.builtin.service", "restart app"));
        book.Plays.Add(play);
        var text = book.ToYaml();
        _ = AnsiblePlaybook.Parse(text);
        _ = AnsibleValidator.Validate(book, AnsibleContext.Empty);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        const int n = 10;
        for (var i = 0; i < n; i++) _ = book.ToYaml();
        var emit = watch.Elapsed.TotalMilliseconds / n;
        watch.Restart();
        for (var i = 0; i < n; i++) _ = AnsibleValidator.Validate(book, AnsibleContext.Empty);
        var validate = watch.Elapsed.TotalMilliseconds / n;
        watch.Restart();
        for (var i = 0; i < n; i++) _ = AnsiblePlaybook.Parse(text);
        var parse = watch.Elapsed.TotalMilliseconds / n;
        Console.WriteLine($"PERF 1,000 tasks, {text.Length / 1024} KB: emit {emit:0.0} ms, validate {validate:0.0} ms, parse {parse:0.0} ms");
        Assert.True(emit + validate < 500);
    }

    [Fact]
    public void Results_are_parsed_from_captured_default_output()
    {
        var output = Lf("""
            PLAY [Configure web servers] ***************************************************

            TASK [Gathering Facts] *********************************************************
            ok: [web1]
            fatal: [web2]: UNREACHABLE! => {"changed": false, "msg": "Failed to connect to the host via ssh: Connection refused", "unreachable": true}
            [WARNING]: Platform linux on host web1 is using the discovered Python interpreter

            TASK [common : Install packages] ***********************************************
            changed: [web1] => (item=nginx)
            ok: [web1] => (item=git)

            TASK [Write the config] ********************************************************
            fatal: [web1]: FAILED! => {"changed": false, "msg": "Could not find or access 'nginx.conf.j2'"}
            ...ignoring

            TASK [Delegated] ***************************************************************
            ok: [web1 -> localhost]

            TASK [Skip me] *****************************************************************
            skipping: [web1]

            RUNNING HANDLER [restart nginx] ************************************************
            changed: [web1]

            PLAY RECAP *********************************************************************
            web1                       : ok=4    changed=2    unreachable=0    failed=0    skipped=1    rescued=0    ignored=1
            web2                       : ok=0    changed=0    unreachable=1    failed=0    skipped=0    rescued=0    ignored=0

            """).Split('\n').Select(l => l == "ok: [web1]" ? "\u001b[0;32mok: [web1]\u001b[0m" : l);
        var r = AnsibleRunResult.Parse(output);
        Assert.Equal(["Configure web servers"], r.Plays);
        Assert.Equal(["Gathering Facts", "common : Install packages", "Write the config", "Delegated", "Skip me", "restart nginx"], r.Tasks.Select(t => t.Task));
        Assert.Equal(["web1", "web2"], r.Hosts);
        Assert.Equal(AnsibleHostStatus.Ok, r.Tasks[0].Hosts["web1"]);
        Assert.Equal(AnsibleHostStatus.Unreachable, r.Tasks[0].Hosts["web2"]);
        Assert.Equal("Failed to connect to the host via ssh: Connection refused", r.Tasks[0].Messages["web2"]);
        Assert.Equal(AnsibleHostStatus.Changed, r.Tasks[1].Hosts["web1"]); // the loop's worst item
        Assert.Equal(AnsibleHostStatus.Ignored, r.Tasks[2].Hosts["web1"]);
        Assert.Equal(AnsibleHostStatus.Ok, r.Tasks[3].Hosts["web1"]);
        Assert.Equal(AnsibleHostStatus.Skipped, r.Tasks[4].Hosts["web1"]);
        Assert.True(r.Tasks[5].IsHandler);
        Assert.Equal([new AnsibleRecap("web1", 4, 2, 0, 0, 1, 0, 1), new AnsibleRecap("web2", 0, 0, 1, 0, 0, 0, 0)], r.Recap);
        Assert.Equal((AnsibleHostStatus.Changed, AnsibleHostStatus.Unreachable), (r.HostSummary("web1"), r.HostSummary("web2")));
        Assert.Single(r.Warnings);

        var syntax = AnsibleRunResult.Parse(["ERROR! the role 'nope' was not found in /work/ansible/roles"]);
        Assert.Single(syntax.Errors);
    }

    [Fact]
    public void Export_collects_what_the_playbook_needs()
    {
        var store = new WorkspaceStore(Directory.CreateDirectory(_root).FullName);
        store.SaveAnsible("site.yml", Lf("""
            ---
            - hosts: all
              vars_files:
                - vars/main.yml
              roles:
                - web
              tasks:
                - ansible.builtin.include_tasks: tasks/extra.yml
                - ansible.builtin.include_role:
                    name: db
            - ansible.builtin.import_playbook: other.yml
            """));
        store.SaveAnsible("other.yml", "---\n- hosts: all\n");
        store.SaveAnsible("unrelated.yml", "---\n- hosts: all\n");
        store.SaveAnsible("vars/main.yml", "---\nx: 1\n");
        store.SaveAnsible("tasks/extra.yml", "---\n[]\n");
        store.SaveAnsible("roles/web/tasks/main.yml", "---\n[]\n");
        store.SaveAnsible("roles/db/tasks/main.yml", "---\n[]\n");
        store.SaveAnsible("roles/unused/tasks/main.yml", "---\n[]\n");
        store.SaveAnsible("inventory/prod.yml", "---\nall: {}\n");
        store.SaveAnsible("group_vars/all.yml", "---\ny: 2\n");
        Assert.Equal(["group_vars/all.yml", "inventory/prod.yml", "other.yml", "roles/db/tasks/main.yml", "roles/web/tasks/main.yml", "site.yml", "tasks/extra.yml", "vars/main.yml"],
            AnsibleExport.Collect(store.AnsiblePath, "site.yml").Keys);

        var zip = Path.Combine(_root, "out.zip");
        AnsibleExport.ToZip(store.AnsiblePath, "site.yml", "inventory/prod.yml", zip);
        using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
        Assert.Contains(archive.Entries, e => e.FullName == "ansible.cfg");
        using var cfg = new StreamReader(archive.GetEntry("ansible.cfg")!.Open());
        Assert.Contains("inventory = ./inventory/prod.yml", cfg.ReadToEnd());
    }
}

static class AnsibleTestExtensions
{
    public static T Also<T>(this T value, Action<T> act)
    {
        act(value);
        return value;
    }
}
