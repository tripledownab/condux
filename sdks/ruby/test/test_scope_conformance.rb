# frozen_string_literal: true

require "json"
require "minitest/autorun"
require_relative "../lib/condux"

# Drives sdks/conformance/scope-layers.tsv: how a request scope layers over the process scope, in every
# SDK that has one. Events go through the public capture path, so what is checked is what the relay
# would receive.
class ScopeConformanceTest < Minitest::Test
  FIXTURE = File.expand_path("../../conformance/scope-layers.tsv", __dir__)
  NONE = "<none>"

  def cases
    File.readlines(FIXTURE, chomp: true).reject { |line| line.strip.empty? || line.start_with?("#") }
        .map { |line| line.split("\t", -1) }
  end

  def teardown
    Condux.clear_scope
  end

  def test_the_fixture_loaded
    # A fixture that failed to load reads exactly like one every case passed, so a floor is asserted.
    assert_operator cases.length, :>=, 15, "#{FIXTURE} looks truncated"
  end

  def test_every_case
    cases.each do |name, process, request, user, tags, contexts, after_user, after_tags, after_contexts|
      bodies = []
      Condux.init(dsn: "http://pub123@relay.test/7", transport: lambda { |_url, _headers, body|
        bodies << JSON.parse(body)
        [202, {}]
      })
      Condux.clear_scope
      apply(process)
      Condux.request_scope do
        apply(request)
        Condux.capture_message("inside")
      end
      Condux.capture_message("after")

      inside, after = bodies.map { |body| describe(body) }
      assert_equal({ user: user, tags: tags, contexts: contexts }, inside, "#{name}: inside the request")
      assert_equal({ user: after_user, tags: after_tags, contexts: after_contexts }, after, "#{name}: after")
    end
  end

  private

  def apply(steps)
    return if steps == NONE

    steps.split(",").each do |step|
      next Condux.clear_scope if step == "clear"

      target, value = step.split("=", 2)
      cleared = value.empty?
      if target == "user"
        Condux.set_user(cleared ? nil : { id: value })
      elsif target.start_with?("tag:")
        Condux.set_tag(target.delete_prefix("tag:"), cleared ? nil : value)
      elsif target.start_with?("ctx:")
        Condux.set_context(target.delete_prefix("ctx:"), cleared ? nil : { value: value })
      else
        raise ArgumentError, "unknown step #{step}"
      end
    end
  end

  def describe(event)
    tags = event["tags"]
    contexts = event["contexts"]
    {
      user: event.key?("user") ? event["user"]["id"].to_s : NONE,
      tags: tags ? tags.sort.map { |key, value| "#{key}=#{value}" }.join(",") : NONE,
      contexts: contexts ? contexts.keys.sort.join(",") : NONE
    }
  end
end
