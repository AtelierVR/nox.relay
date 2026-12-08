// Browser WebTransport bridge for Nox.Relay.Core.Connectors.WebTransportConnector.
// One transport per id. Requests travel on their own bi-directional stream (one framed message, then
// the send side closes), transforms and voice travel as unreliable datagrams. The C# side owns the framing.

var nox_webtransport_states = {};

function nox_webtransport_dispatch_close(id, reason) {
  var state = nox_webtransport_states[id];
  if (!state) return;

  delete nox_webtransport_states[id];
  state.closed = true;

  if (state.on_close) {
    var ptr = stringToNewUTF8(reason || 'closed');
    {{{ makeDynCall('vii', 'state.on_close') }}}(id, ptr);
    _free(ptr);
  }
}

function nox_webtransport_pump_datagrams(id, state) {
  var reader;
  try {
    reader = state.transport.datagrams.readable.getReader();
  } catch (error) {
    return;
  }

  var pump = function () {
    reader.read().then(function (result) {
      if (result.done || state.closed) return;

      var bytes = result.value;
      if (bytes && bytes.length > 0 && state.on_datagram) {
        var ptr = _malloc(bytes.length);
        HEAPU8.set(bytes, ptr);
        {{{ makeDynCall('viii', 'state.on_datagram') }}}(id, ptr, bytes.length);
        _free(ptr);
      }

      pump();
    }).catch(function () {
      // The datagram stream ends with the transport: the close callback reports it.
    });
  };

  pump();
}

function nox_webtransport_pump_stream(id, state, token, pair) {
  var reader = pair.readable.getReader();

  var pump = function () {
    reader.read().then(function (result) {
      if (result.done) {
        delete state.streams[token];
        if (!state.closed && state.on_end)
          {{{ makeDynCall('vii', 'state.on_end') }}}(id, token);
        return;
      }

      var bytes = result.value;
      if (bytes && bytes.length > 0 && state.on_message) {
        var ptr = _malloc(bytes.length);
        HEAPU8.set(bytes, ptr);
        {{{ makeDynCall('viiii', 'state.on_message') }}}(id, token, ptr, bytes.length);
        _free(ptr);
      }

      pump();
    }).catch(function () {
      delete state.streams[token];
      if (!state.closed && state.on_end)
        {{{ makeDynCall('vii', 'state.on_end') }}}(id, token);
    });
  };

  pump();
}

mergeInto(LibraryManager.library, {
  nox_webtransport_is_supported: function () {
    return typeof WebTransport !== 'undefined' ? 1 : 0;
  },

  nox_webtransport_create: function (url_ptr, id, on_open, on_datagram, on_message, on_end, on_close) {
    var state = {
      transport: null,
      on_datagram: on_datagram,
      on_message: on_message,
      on_end: on_end,
      on_close: on_close,
      streams: {},
      next_stream: 1,
      datagram_writer: null,
      closed: false
    };

    if (typeof WebTransport === 'undefined') {
      nox_webtransport_dispatch_close(id, 'WebTransport unavailable');
      return;
    }

    try {
      state.transport = new WebTransport(UTF8ToString(url_ptr));
    } catch (error) {
      nox_webtransport_dispatch_close(id, '' + error);
      return;
    }

    nox_webtransport_states[id] = state;

    state.transport.ready.then(function () {
      if (state.closed) return;

      nox_webtransport_pump_datagrams(id, state);
      {{{ makeDynCall('vii', 'on_open') }}}(id, 1);
    }).catch(function (error) {
      nox_webtransport_dispatch_close(id, '' + error);
    });

    state.transport.closed.then(function () {
      nox_webtransport_dispatch_close(id, 'closed by peer');
    }).catch(function (error) {
      nox_webtransport_dispatch_close(id, '' + error);
    });
  },

  nox_webtransport_create_stream: function (id) {
    var state = nox_webtransport_states[id];
    if (!state || state.closed || !state.transport) return 0;

    try {
      var pair = state.transport.createBidirectionalStream();
      var token = state.next_stream++;
      state.streams[token] = pair;
      nox_webtransport_pump_stream(id, state, token, pair);
      return token;
    } catch (error) {
      return 0;
    }
  },

  nox_webtransport_send_on_stream: function (id, stream, data_ptr, length) {
    var state = nox_webtransport_states[id];
    if (!state || state.closed || length <= 0) return 0;

    var pair = state.streams[stream];
    if (!pair) return 0;

    try {
      var bytes = HEAPU8.slice(data_ptr, data_ptr + length);

      if (!pair.writer) pair.writer = pair.writable.getWriter();

      // One framed message per stream: close the send side so the relay sees the end of the request.
      pair.writer.write(bytes).then(function () {
        return pair.writer.close();
      }).catch(function () {
        // The reply is read through nox_webtransport_pump_stream: a write failure is not fatal here.
      });

      return 1;
    } catch (error) {
      return 0;
    }
  },

  nox_webtransport_send_datagram: function (id, data_ptr, length) {
    var state = nox_webtransport_states[id];
    if (!state || state.closed || !state.transport || length <= 0) return 0;

    try {
      if (!state.datagram_writer)
        state.datagram_writer = state.transport.datagrams.createWritable().getWriter();

      state.datagram_writer.write(HEAPU8.slice(data_ptr, data_ptr + length));
      return 1;
    } catch (error) {
      return 0;
    }
  },

  nox_webtransport_max_datagram_size: function (id) {
    var state = nox_webtransport_states[id];
    if (!state || !state.transport || !state.transport.datagrams) return 0;

    return state.transport.datagrams.maxDatagramSize | 0;
  },

  nox_webtransport_close: function (id) {
    var state = nox_webtransport_states[id];
    if (!state) return;

    delete nox_webtransport_states[id];
    state.closed = true;
    state.on_datagram = 0;
    state.on_message = 0;
    state.on_end = 0;
    state.on_close = 0;

    try {
      if (state.transport) state.transport.close();
    } catch (error) {
      // Closing an already dead transport is expected.
    }
  }
});
