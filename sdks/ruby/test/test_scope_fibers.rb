# frozen_string_literal: true

require "json"
require "minitest/autorun"
require_relative "../lib/condux"

# The request scope and the fibers and threads around it. A thread given the request's thread locals (as
# Rails' ActionController::Live does) shares that request's scope. Any other fiber or thread a request
# starts, however long it lives and whatever work it later runs, never carries that request's user and
# never writes the process scope, where a value would ride every later event. Request fibers interleaved
# on one thread keep their own.
class ScopeFibersTest < Minitest::Test
  def setup
    Condux.clear_scope
    @events = Queue.new
    Condux.init(dsn: "http://pub123@relay.test/7", transport: lambda { |_url, _headers, body|
      @events << JSON.parse(body)
      [202, {}]
    })
  end

  def teardown
    Condux.clear_scope
  end

  def events
    Array.new(@events.size) { @events.pop }
  end

  def requires_fiber_storage
    skip "fiber storage needs Ruby 3.2" unless Condux::Scope::INHERITED_STORAGE
  end

  def test_a_fiber_the_request_starts_never_writes_the_process_scope
    requires_fiber_storage
    Condux.set_tag("plan", "free")
    Condux.request_scope do
      Fiber.new { Condux.set_user({ id: "from-fiber" }); Condux.set_tag("from_fiber", "1") }.resume
    end
    Condux.capture_message("after")

    after = events.last
    assert_nil after["user"]
    assert_equal({ "plan" => "free" }, after["tags"], "a child fiber's write must not reach the process scope")
  end

  # What ActionController::Live does: run the action on another thread after copying the request
  # thread's locals into it. That thread is the request's, so it shares the request's scope, on every Ruby.
  def test_a_thread_given_the_request_locals_shares_the_request_scope
    Condux.request_scope do
      Condux.set_user({ id: "alice" })
      locals = Thread.current.keys.map { |key| [key, Thread.current[key]] }
      Thread.new do
        locals.each { |key, value| Thread.current[key] = value }
        Condux.set_tag("streamed", "1")
        Condux.capture_message("from the streaming thread")
      end.join
    end
    Condux.capture_message("another request")

    streamed, other = events
    assert_equal({ "id" => "alice" }, streamed["user"])
    assert_equal({ "streamed" => "1" }, streamed["tags"])
    assert_nil other["user"], "the streaming thread's request must not reach other events"
    assert_nil other["tags"]
  end

  # A worker thread first started during alice's request, which is still running, then runs a job for
  # bob's request and one posted outside any request. Ruby copies fiber storage into the new thread.
  def test_a_pool_worker_started_during_a_request_never_carries_that_request_user
    jobs = Queue.new
    worker = nil
    alice_running = Queue.new
    release_alice = Queue.new
    alice = Thread.new do
      Condux.request_scope do
        Condux.set_user({ id: "alice" })
        worker = Thread.new { while (job = jobs.pop) != :stop do job.call end }
        alice_running << true
        release_alice.pop
      end
    end
    alice_running.pop

    done = Queue.new
    Condux.request_scope do
      Condux.set_user({ id: "bob" })
      jobs << -> { Condux.capture_message("job posted by bob"); done << true }
      done.pop
    end
    jobs << -> { Condux.set_tag("job", "x"); Condux.capture_message("job posted outside any request"); done << true }
    done.pop
    release_alice << true
    alice.join
    jobs << :stop
    worker.join
    Condux.capture_message("after the jobs")

    captured = events
    assert_equal 3, captured.length
    captured.each do |event|
      refute_equal({ "id" => "alice" }, event["user"], "#{event['message']} carried alice's user")
    end
    # Without fiber storage (Ruby before 3.2) the worker inherits nothing, so its job is plain code outside
    # any request and writes the process scope by design. From 3.2 it descends from alice's request, so that write is dropped.
    return unless Condux::Scope::INHERITED_STORAGE

    assert_nil captured.last["tags"], "a worker's unscoped write must not reach the process scope"
  end

  # An Async-style worker fiber first started inside alice's request, then handed a job by bob's request
  # on the same thread while alice's is still in flight.
  def test_a_worker_fiber_started_in_one_request_never_carries_its_user_into_another
    requires_fiber_storage
    worker = nil
    alice = Fiber.new do
      Condux.request_scope do
        Condux.set_user({ id: "alice" })
        worker = Fiber.new do
          job = Fiber.yield
          loop { job.call; job = Fiber.yield }
        end
        worker.resume
        Fiber.yield
      end
    end
    bob = Fiber.new do
      Condux.request_scope do
        Condux.set_user({ id: "bob" })
        worker.resume(-> { Condux.capture_message("job for bob") })
      end
    end
    alice.resume
    bob.resume

    job = events.first
    refute_equal({ "id" => "alice" }, job["user"], "bob's job carried alice's user")
  end

  # A fiber created in alice's request, resumed after it ended and again inside bob's request.
  def test_a_fiber_that_outlives_its_request_never_carries_that_request_user
    requires_fiber_storage
    late = nil
    Condux.request_scope do
      Condux.set_user({ id: "alice" })
      late = Fiber.new do
        2.times do
          Condux.set_tag("late", "1")
          Condux.capture_message("from the late fiber")
          Fiber.yield
        end
      end
    end
    late.resume
    Condux.request_scope do
      Condux.set_user({ id: "bob" })
      late.resume
    end
    Condux.capture_message("after")

    captured = events
    assert_equal 3, captured.length
    captured.first(2).each { |event| assert_nil event["user"], "the late fiber carried #{event['user']}" }
    assert_nil captured.last["tags"], "the late fiber's write must not reach the process scope"
  end

  # A streaming thread created during alice's request clears its scope after the request ended, sets a
  # user, then has its locals cleaned up (as Rails does) and runs a later job.
  def test_clearing_a_scope_after_the_request_never_reaches_later_work
    jobs = Queue.new
    done = Queue.new
    worker = nil
    Condux.request_scope do
      Condux.set_user({ id: "alice" })
      locals = Thread.current.keys.map { |key| [key, Thread.current[key]] }
      worker = Thread.new do
        locals.each { |key, value| Thread.current[key] = value }
        done << true
        jobs.pop.call
        jobs.pop.call
      end
      done.pop
    end
    jobs << lambda {
      Condux.clear_scope
      Condux.set_user({ id: "alice-after-clear" })
      Thread.current.keys.each { |key| Thread.current[key] = nil }
    }
    jobs << -> { Condux.capture_message("later job") }
    worker.join
    Condux.capture_message("elsewhere")

    captured = events
    assert_equal 2, captured.length
    captured.each do |event|
      refute_equal({ "id" => "alice-after-clear" }, event["user"], "#{event['message']} carried the cleared scope's user")
    end
  end

  # Two threads a request starts: what one sets in its empty scope must not reach the other.
  def test_what_one_descendant_sets_never_reaches_another
    requires_fiber_storage
    first_set = Queue.new
    second = nil
    Condux.request_scope do
      Condux.set_user({ id: "alice" })
      Thread.new { Condux.set_user({ id: "from-first" }); Condux.set_tag("first", "1"); first_set << true }.join
      first_set.pop
      second = Thread.new { Condux.capture_message("from the second") }
    end
    second.join

    event = events.first
    assert_nil event["user"], "the second descendant carried #{event['user']}"
    assert_nil event["tags"]
  end

  def test_request_fibers_interleaved_on_one_thread_keep_their_own_user
    requests = %w[alice bob carol].map do |user|
      Fiber.new do
        Condux.request_scope do
          Condux.set_user({ id: user })
          Fiber.yield
          Condux.capture_message("failure for #{user}")
        end
      end
    end
    requests.each(&:resume)
    # Resumed in the order they started, not reversed: a reversed order unwinds nested scopes like a
    # stack and would pass even with one scope shared by the whole thread.
    requests.each(&:resume)

    captured = events
    assert_equal 3, captured.length
    captured.each do |event|
      assert_equal event["message"].delete_prefix("failure for "), event["user"]["id"]
    end
  end
end
