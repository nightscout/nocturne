// The settings page's values. Clay saves them in localStorage under CLAY_KEY, by message key name.

var models = require('./models');

var CLAY_KEY = 'clay-settings';

var SettingKey = Object.freeze({
  ServerUrl: 'ServerUrl',
  Units: 'Units',
  SignOut: 'SignOut'
});

var UnitsSetting = Object.freeze({
  Server: 'Server',
  MgDl: models.GlucoseUnit.MgDl,
  Mmol: models.GlucoseUnit.Mmol
});

function read(store) {
  var values = store.get(CLAY_KEY) || {};
  return {
    serverUrl: values[SettingKey.ServerUrl] || '',
    units: values[SettingKey.Units] || UnitsSetting.Server,
    signOut: values[SettingKey.SignOut] === true
  };
}

// Sign-out is an action, not a state: clear it once it is done.
function clearSignOut(store) {
  var values = store.get(CLAY_KEY) || {};
  values[SettingKey.SignOut] = false;
  store.set(CLAY_KEY, values);
}

module.exports = {
  SettingKey: SettingKey,
  UnitsSetting: UnitsSetting,
  read: read,
  clearSignOut: clearSignOut
};
