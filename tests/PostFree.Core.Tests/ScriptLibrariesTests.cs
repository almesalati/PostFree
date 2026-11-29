using System.Net;
using PostFree.Core.Http;
using PostFree.Core.Model;
using PostFree.Core.Scripting;

namespace PostFree.Core.Tests;

/// <summary>require() and the lodash, moment and uuid modules.</summary>
public sealed class ScriptLibrariesTests
{
    static readonly HttpEngine Http = new(new CookieContainer(), new HttpClientHandler());

    static (string? Error, string[] Console) Exec(string script, int? timeoutMs = null)
    {
        var ctx = new ScriptContext(new VariableContext(), new RequestItem { Url = "http://api.test" });
        var engine = timeoutMs is { } t ? new ScriptEngine(Http, TimeSpan.FromMilliseconds(t)) : new ScriptEngine(Http);
        return (engine.Run(script, ctx, TestContext.Current.CancellationToken), [.. ctx.Console]);
    }

    static string[] Run(string script)
    {
        var (error, console) = Exec(script);
        Assert.Null(error);
        return console;
    }

    [Fact]
    public void Libraries_load_only_when_used_and_unknown_modules_list_the_available_ones()
    {
        Assert.Equal(["undefined"], Run("pf.variables.set('a', 1); console.log(typeof __pf_tool);"));
        Assert.Equal(["function"], Run("CryptoJS.MD5('a'); console.log(typeof __pf_tool);"));
        Assert.Equal("Line 1: require: 'chai' isn't available; available: atob, btoa, crypto-js, lodash, moment, uuid, or a library script as 'scripts/<path>'", Exec("require('chai')").Error);
        Assert.Equal(["aGk=", "hi", "true"], Run("console.log(require('btoa')('hi')); console.log(require('atob')('aGk=')); console.log(require('lodash') === _);"));
    }

    [Fact]
    public void Time_limit_still_applies_after_a_library_loads()
    {
        Assert.StartsWith("Script timed out", Exec("require('lodash'); while (true) {}", timeoutMs: 300).Error);
    }

    [Fact]
    public void Lodash_subset_behaves_like_lodash()
    {
        Assert.Equal(
        [
            "3", "d", "true", "false",
            """{"a":{"b":[{"c":3}]},"x":{"y":[null,7]}}""",
            """{"a":1,"c":3}""", """{"b":2}""",
            """["ann","bob"]""", """[{"n":"bob","age":30}]""", """{"n":"ann","age":20}""", "1",
            """["ann","bob","cy"]""", """["bob","cy","ann"]""", """{"20":["ann","cy"],"30":["bob"]}""",
            "[1,2,3]", """[[1,2],[3,4],[5]]""", "[1,2,3,[4]]", "true true false", "true false",
            """{"a":{"b":1,"c":2},"l":[1,3]}""", "fooBar foo-bar foo_bar Foo", "abc --abc 0042",
            "[0,1,2,3]", "[0,2,4]", "[\"0\",\"1\"]", "6 3",
        ], Run("""
            const log = v => console.log(typeof v === 'string' ? v : JSON.stringify(v));
            const o = { a: { b: [{ c: 3 }] } };
            log(String(_.get(o, 'a.b[0].c'))); log(_.get(o, 'a.x', 'd')); log(String(_.has(o, ['a', 'b']))); log(String(_.has(o, 'a.z')));
            log(_.set(o, 'x.y[1]', 7));
            log(_.pick({ a: 1, b: 2, c: 3 }, ['a', 'c'])); log(_.omit({ a: 1, b: 2, c: 3 }, 'a', 'c'));
            const people = [{ n: 'bob', age: 30 }, { n: 'ann', age: 20 }, { n: 'cy', age: 20 }];
            log(_.map(_.filter(people, p => p.n !== 'cy'), 'n').sort()); log(_.filter(people, { age: 30 }));
            log(_.find(people, ['n', 'ann'])); log(String(_.findIndex(people, { n: 'ann' })));
            log(_.map(_.sortBy(people, 'n'), 'n')); log(_.map(_.orderBy(people, ['age', 'n'], ['desc', 'desc']), 'n'));
            log(_.mapValues(_.groupBy(people, 'age'), g => _.map(g, 'n')));
            log(_.uniq([1, 2, 1, 3])); log(_.chunk([1, 2, 3, 4, 5], 2)); log(_.flatten([1, [2], [3, [4]]]));
            log([_.isEmpty({}), _.isEmpty([]), _.isEmpty({ a: 1 })].join(' '));
            log([_.isEqual({ a: [1, { b: 2 }] }, { a: [1, { b: 2 }] }), _.isEqual([1], [2])].join(' '));
            const src = { a: { b: 1 } }, copy = _.cloneDeep(src); copy.a.b = 9;
            log(_.merge({ a: { b: src.a.b }, l: [1, 2] }, { a: { c: 2 }, l: [undefined, 3] }));
            log([_.camelCase('Foo Bar'), _.kebabCase('fooBar'), _.snakeCase('Foo-Bar'), _.capitalize('fOO')].join(' '));
            log([_.trim('--abc--', '-'), _.padStart('abc', 5, '-'), _.padStart(42, 4, '0')].join(' '));
            log(_.range(4)); log(_.range(0, 6, 2)); log(_.keys([1, 2]));
            log(String(_.sum([1, 2, 3])) + ' ' + _.uniqBy([{ i: 1 }, { i: 1 }, { i: 2 }, { i: 3 }], 'i').length);
            let n = 0; _.each([1, 2, 3], () => { n++; return n < 2 ? undefined : false; });
            const r = _.random(1, 3), s = _.sample([5]), sh = _.shuffle([1, 2, 3]).sort();
            if (n !== 2 || r < 1 || r > 3 || r % 1 || s !== 5 || sh.join() !== '1,2,3' || _.times(3, i => i * 2).join() !== '0,2,4') throw new Error('random helpers');
            """));
    }

    [Fact]
    public void Moment_subset_formats_and_does_date_math()
    {
        Assert.Equal(
        [
            "2024-05-01 09:05:03.007 at Wednesday 1st May 1714554303 1714554303007 +0000 AM 09",
            "2024-05-01T09:05:03Z", "2024-05-01T09:05:03.007Z",
            "2024-02-29", "2024-05-01T00:00:00.000Z", "2024-05-31T23:59:59.999Z", "2024-04-28",
            "2 60 -2 1.5", "true true true", "1714554303", "2024-05-01T08:05:03.007Z", "true",
        ], Run("""
            const moment = require('moment');
            const t = moment.utc('2024-05-01T09:05:03.007Z');
            console.log(t.format('YYYY-MM-DD HH:mm:ss.SSS [at] dddd Do MMM X x ZZ A hh'));
            console.log(t.format()); console.log(t.toISOString());
            console.log(moment.utc('2024-01-31').add(1, 'month').format('YYYY-MM-DD'));
            console.log(t.clone().startOf('day').toISOString()); console.log(t.clone().endOf('month').toISOString());
            console.log(t.clone().startOf('week').format('YYYY-MM-DD'));
            const a = moment.utc('2024-03-01'), b = moment.utc('2024-01-01');
            console.log([a.diff(b, 'months'), a.diff(b, 'days'), b.diff(a, 'months'), moment.utc('2024-01-01T12:00:00').diff(b, 'days', true) * 3].join(' '));
            console.log([b.isBefore(a), a.isAfter(b), a.isSame('2024-03-01T05:00:00Z', 'day')].join(' '));
            console.log(String(t.unix()));
            console.log(t.clone().subtract(1, 'hours').toISOString());
            console.log(String(moment().isValid() && Math.abs(moment().valueOf() - Date.now()) < 5000));
            """));
    }

    [Fact]
    public void Uuid_module_generates_and_validates()
    {
        Assert.Equal(["true 4", "true 7", "true", "false"], Run("""
            const uuid = require('uuid');
            const a = uuid.v4(), b = uuid.v7();
            console.log(uuid.validate(a) + ' ' + uuid.version(a));
            console.log(uuid.validate(b) + ' ' + uuid.version(b));
            console.log(String(uuid.validate(uuid())));
            console.log(String(uuid.validate('nope')));
            """));
    }

    [Fact]
    public void Pm_tools_runs_the_offline_developer_tools()
    {
        var ctx = new ScriptContext(new VariableContext(), new RequestItem { Url = "http://api.test" });
        var error = new ScriptEngine(new HttpEngine(new System.Net.CookieContainer())).Run("""
            pf.environment.set('b64', pf.tools.run('enc-base64', 'hi there', { mode: 'Encode' }));
            pf.environment.set('back', pf.tools.base64(pf.environment.get('b64'), true));
            pf.environment.set('totp', pf.tools.totp('JBSWY3DPEHPK3PXP'));
            pf.environment.set('unix', pf.tools.timestamp('1730203200')['ISO 8601 (UTC)']);
            pf.environment.set('listed', String(pf.tools.list().some(t => t.id === 'crypto-hash')));
            pf.environment.set('noNetwork', String(pf.tools.list().some(t => t.id === 'sec-tls-inspect')));
            try { pf.tools.run('enc-base64', '%%%'); } catch (e) { pf.environment.set('err', e.message); }
            """, ctx, TestContext.Current.CancellationToken);

        Assert.Null(error);
        var env = ctx.Vars.Environment;
        Assert.Equal("aGkgdGhlcmU=", env["b64"]);
        Assert.Equal("hi there", env["back"]);
        Assert.Matches("^[0-9]{6}$", env["totp"]);
        Assert.StartsWith("2024-10-29T12:00:00", env["unix"]);
        Assert.Equal("true", env["listed"]);
        Assert.Equal("false", env["noNetwork"]);
        Assert.StartsWith("enc-base64: ", env["err"]);
    }

    [Fact]
    public void Pm_tools_shortcuts_convert_data_and_describe_tools()
    {
        var ctx = new ScriptContext(new VariableContext(), new RequestItem { Url = "http://api.test" });
        var error = new ScriptEngine(new HttpEngine(new System.Net.CookieContainer())).Run("""
            const set = (k, v) => pf.environment.set(k, typeof v === 'string' ? v : JSON.stringify(v));
            set('url', pf.tools.url('a b&c'));
            set('hex', pf.tools.hex('hi'));
            set('html', pf.tools.html('<b>'));
            set('min', pf.tools.minifyJson({ a: [1, 2] }));
            set('pretty', pf.tools.formatJson('{"a":1}'));
            set('path', pf.tools.jsonPath({ items: [{ id: 1 }, { id: 2 }] }, '$.items[*].id'));
            set('yaml', pf.tools.yamlToJson(pf.tools.jsonToYaml({ name: 'x', n: 2 })));
            set('csv', pf.tools.csvToJson('id,name\n1,a'));
            set('case', pf.tools.case('user id', 'snake_case'));
            set('opts', pf.tools.options('enc-url').map(o => o.key));
            set('none', pf.tools.options('nope'));
            set('found', pf.tools.find('yaml').map(t => t.id).sort());
            """, ctx, TestContext.Current.CancellationToken);

        Assert.Null(error);
        var env = ctx.Vars.Environment;
        Assert.Equal("a%20b%26c", env["url"]);
        Assert.Equal("6869", env["hex"]);
        Assert.Equal("&lt;b&gt;", env["html"]);
        Assert.Equal("""{"a":[1,2]}""", env["min"]);
        Assert.Equal("{\n  \"a\": 1\n}", env["pretty"].ReplaceLineEndings("\n"));
        Assert.Equal("[1,2]", env["path"]);
        Assert.Equal("""{"name":"x","n":2}""", env["yaml"]);
        Assert.Equal("""[{"id":1,"name":"a"}]""", env["csv"]);
        Assert.Equal("user_id", env["case"]);
        Assert.Equal("""["mode"]""", env["opts"]);
        Assert.Equal("null", env["none"]);
        Assert.Equal("""["data-json-yaml","data-yaml-json"]""", env["found"]);
    }
}
