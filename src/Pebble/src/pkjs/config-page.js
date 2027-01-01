// The settings page's own script. Clay sends this function to the page as text, so it can use
// nothing from this file's scope: the enums and the first state arrive in `meta.userData`. Clay
// pastes that text with String.replace, so the function must hold no dollar sign before a quote,
// an ampersand, a digit or another dollar sign.

module.exports = function () {
  var clay = this;
  var data = clay.meta.userData;
  var Phase = data.Phase;
  var MessageType = data.MessageType;
  var POLL_MS = 2000;
  var FEEDER = 'pkjs';
  // The Pebble app asks once in passing, then only marks the shield above the page.
  var ALLOW = 'Tap the shield icon at the top of this page and allow the connection. ' +
    'The sign-in then continues.';

  clay.on(clay.EVENTS.AFTER_BUILD, function () {
    var bridge = window.Pebble || {};
    // An older Pebble app has no messages from the page. The person then saves, and the watch, or
    // this page when it is opened again, shows the code.
    var canAsk = typeof bridge.sendMessage === 'function';
    var canOpen = typeof bridge.openUrl === 'function';
    var server = clay.getItemByMessageKey(data.serverKey);
    var button = clay.getItemById(data.buttonId);
    var text = clay.getItemById(data.statusId);
    var toggles = data.features.map(function (feature) {
      return { item: clay.getItemByMessageKey(feature.key), feature: feature.feature, name: feature.name };
    });
    var status = data.status;
    // The address `status` is about. A phone keyboard can send an input event after the tap on
    // Sign in, with the text unchanged: that is not an edit.
    var address = typed();
    // The address was edited since `status` was read, so `status` is about another server.
    var edited = false;
    // Open the browser as soon as the link arrives: the person has just tapped Sign in.
    var openWhenReady = false;
    var asking = false;

    function typed() {
      return String(server.get()).trim();
    }

    // As text: the server's words never become markup.
    function say(words) {
      text.$manipulatorTarget[0].textContent = words.trim();
    }

    function label(words) {
      button.$manipulatorTarget[0].textContent = words;
    }

    function turnedOn() {
      return toggles.filter(function (toggle) { return toggle.item.get(); });
    }

    // What is turned on here and not yet allowed in Nocturne.
    function toAllow() {
      return turnedOn().filter(function (toggle) { return status.allowed.indexOf(toggle.feature) < 0; });
    }

    function mustAllow() {
      return !edited && status.phase === Phase.Reading && toAllow().length > 0;
    }

    function hasLink() {
      return !edited && !!status.link && (status.phase === Phase.SigningIn || mustAllow());
    }

    function approval() {
      return 'Code: ' + status.code + '. ' + (canOpen
        ? 'Make sure that the sign-in page shows this code. Approve the sign-in, then come back here.'
        : 'In your browser, go to ' + status.address + ' and enter the code.');
    }

    function allowText() {
      if (status.link) {
        return approval();
      }
      var names = toAllow().map(function (toggle) { return toggle.name; }).join(' and ');
      if (!canAsk) {
        return 'To ' + names + ', turn on "Sign out when I save" and save. Then sign in again.';
      }
      if (status.allowRefused) {
        return 'You did not allow it in Nocturne. To ' + names + ', allow it there.';
      }
      if (status.problem) {
        return status.problem + '. ' + (status.mayNeedPermission ? ALLOW : 'Try again.');
      }
      return 'To ' + names + ', allow it in Nocturne.';
    }

    // How the upload stands, since the page was saved with it turned on.
    function healthText() {
      var health = status.health;
      var on = turnedOn().some(function (toggle) { return toggle.feature === data.Feature.Health; });
      if (!on) {
        return '';
      }
      if (health.problem) {
        return 'Steps and heart rate are not sent: ' + health.problem + '.';
      }
      return health.sentTo ? 'Steps and heart rate are sent up to ' + new Date(health.sentTo).toLocaleString() + '.' : '';
    }

    function render() {
      label(hasLink() && canOpen ? 'Open the sign-in page' : mustAllow() ? 'Allow in Nocturne' : 'Sign in');
      if (canAsk && (edited || status.phase !== Phase.Reading || mustAllow())) {
        button.show();
      } else {
        button.hide();
      }
      if (edited || status.phase === Phase.NoServer) {
        say(canAsk ? '' : 'Save, then open this page again to see the sign-in code.');
      } else if (status.phase === Phase.Reading) {
        say('Signed in to ' + status.server + '. ' +
          (mustAllow() ? allowText() : (status.problem ? status.problem + '. ' : '') + healthText()));
      } else if (status.phase === Phase.Refused) {
        say('Sign-in refused.');
      } else if (status.link) {
        say(approval());
      } else if (status.problem) {
        say(status.problem + '. ' + (status.mayNeedPermission ? ALLOW : 'This page tries again.'));
      } else {
        say('Connecting to ' + status.server + '. This can take a few seconds. If nothing happens: ' + ALLOW);
      }
    }

    function openLink() {
      openWhenReady = false;
      bridge.openUrl(status.link).then(null, function () {
        canOpen = false;
        render();
      });
    }

    function ask(message) {
      asking = true;
      bridge.sendMessage(FEEDER, message).then(function (reply) {
        asking = false;
        if (!reply || reply.error || !reply.phase) {
          throw new Error('no answer');
        }
        if (edited) {
          return;
        }
        status = reply;
        render();
        if (openWhenReady && canOpen && hasLink()) {
          openLink();
        }
      }).then(null, function () {
        asking = false;
        if (message.type === MessageType.SignIn) {
          openWhenReady = false;
          say('The watchface did not answer. Make sure that it is open on the watch, then try again.');
        }
      });
    }

    server.on('input', function () {
      if (typed() === address) {
        return;
      }
      edited = true;
      openWhenReady = false;
      // The yes was for the server that stood there.
      toggles.forEach(function (toggle) {
        if (toggle.feature === data.Feature.Health) {
          toggle.item.set(false);
        }
      });
      render();
    });

    button.on('click', function () {
      if (hasLink() && canOpen) {
        openLink();
        return;
      }
      if (!typed()) {
        say('Enter your Nocturne server first.');
        return;
      }
      address = typed();
      edited = false;
      openWhenReady = true;
      say('Connecting to your server.');
      ask({
        type: MessageType.SignIn,
        serverUrl: address,
        features: turnedOn().map(function (toggle) { return toggle.feature; })
      });
    });

    toggles.forEach(function (toggle) { toggle.item.on('change', render); });

    function poll() {
      if (!asking && !edited && (status.phase === Phase.SigningIn || status.allowing)) {
        ask({ type: MessageType.Status });
      }
    }

    render();
    if (canAsk) {
      setInterval(poll, POLL_MS);
      document.addEventListener('visibilitychange', poll);
    }
  });
};
