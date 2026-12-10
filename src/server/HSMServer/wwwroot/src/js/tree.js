import { initDropzone } from "./dashboard";

window.NodeType = { Folder: 0, Product: 1, Node: 2, Sensor: 3, Disabled: 4 };

const AjaxPost = {
    type: 'POST',
    cache: false,
    async: true
};

var searchInterval = 1000; // 1 sec
var searchClientRefresh = false;
var searchServerRefresh = false;
var emptySearch = false;
var prevState = undefined;

let isInitialLoad = true;
let lastActivity = Date.now();
let isCheckingActive = false;
let wasNotified = false;
let isRefreshing = false;
let currentTreeInterval;

const inactiveThreshold = 30000; //30sec
const inactiveUpdatePeriod = 3; //3min
const invisibleUpdatePeriod = 10; //3min


window.initializeTree = function () {
    initializeTreeInternal();
    initializeTreeNode();

    document.removeEventListener('mousemove', updateActivity);
    document.removeEventListener('keypress', updateActivity);
    document.removeEventListener('click', updateActivity);
    document.removeEventListener('scroll', updateActivity);

    document.addEventListener('mousemove', updateActivity);
    document.addEventListener('keypress', updateActivity);
    document.addEventListener('click', updateActivity);
    document.addEventListener('scroll', updateActivity);

    //5 sec
    setInterval(checkInactivity, 5000);
}






function checkInactivity() {

    if (isCheckingActive) {
        console.log('Inactivity check is already in progress. Skipped.');
        return;
    }

    isCheckingActive = true;

    try {
        const inactiveTime = Date.now() - lastActivity;

        if (inactiveTime > inactiveThreshold && !wasNotified) {
            changeTreeActivity(Status.NOTACTIVE);
            wasNotified = true; 
        } else if (inactiveTime <= inactiveThreshold) {
            wasNotified = false; 
        }
    } catch (error) {
        console.error('Error in inactivity check:', error);
    } finally {
        isCheckingActive = false;
    }
}


function updateActivity() {

    //turn on updates
    changeTreeActivity(Status.ACTIVE);
    lastActivity = Date.now();
}


function closeNodeHandler(e, data) {
    if (collapseButton.isTriggered)
        return;

    $.ajax({
        type: 'put',
        url: closeNode,
        cache: false,
        contentType: 'application/json',
        data: JSON.stringify({
            nodeIds: [data.node.id],
            isSearch: $('#search_input').val() !== ''
        })
    }).done(function () {
        $('#jstree').jstree('close_all', data.node.id)
    })
}



function refreshTreeHandler(e, data) {

    if (isRefreshing) {
        console.log('refreshTreeHandler: Refresh already in progress, skipping');
        return;
    }

    if (isInitialLoad) {
        console.log('refreshTreeHandler: Skipping during initial load');
        return;
    }

    isRefreshing = true;

    try {

        clearTimeout(refreshTreeTimeoutId);

        refreshTreeTimeoutId = setTimeout(updateTreeTimer, currentTreeInterval);

        if (window.hasOwnProperty('updateSelectedNodeDataTimeoutId')) {
            updateSelectedNodeDataTimeoutId = setTimeout(updateSelectedNodeData, window.treeInterval);
        }

        if (searchClientRefresh) {
            $(this).jstree(true).get_json('#', { flat: true }).forEach((node) => {
                if (node.state.loaded === true)
                    $(this).jstree('open_node', node.id);
            })

            $(this).show();
            $('#jstreeSpinner').addClass('d-none');
            searchClientRefresh = false;
        }

        if (!prevState || jQuery.isEmptyObject(prevState)) {
            console.log('refreshTreeHandler: restoring tree state from localStorage');
            const savedState = localStorage.getItem('jstree');
            if (savedState) {
                try {
                    const jstreeState = JSON.parse(savedState);
                    if (jstreeState.state && jstreeState.state.core) {
                        jstreeState.state.core.open.forEach((node) => {
                            $(this).jstree('open_node', node);
                        });
                        jstreeState.state.core.selected.forEach((node) => {
                            $(this).jstree('open_node', node);
                            $(this).jstree('select_node', node);
                        });
                    }
                } catch (e) {
                    console.error('Error parsing jstree state from localStorage', e);
                }
            }
            prevState = undefined;
        }

        if (emptySearch !== undefined && emptySearch === true) {
            let selectedIds = $('#jstree').jstree('get_selected');
            if (selectedIds.length > 0) {
                const el = document.getElementById(selectedIds[0]);
                if (el) el.scrollIntoView();
            }

            emptySearch = false;
            searchServerRefresh = false;
        }

        const treeWrapper = document.querySelector('.tree-wrapper');
        const savedPosition = treeWrapper.dataset.scrollPosition || 0;
        treeWrapper.scrollTop = savedPosition;
    }
    finally {
        isRefreshing = false;
    }

 }

function dblClickHandler(event) {

    if (!$("#nav_link_Home").hasClass("active")) {
        let node = $(event.target).closest("li");
        redirectToHome(node.attr('id'));
    }

}

function openNodeHandler(e, data) {
    collapseButton.reset();
}



function initializeTreeInternal() {

    initDropzone();

    currentTreeInterval = getCurrentUpdateTreeInterval();


    $('#jstree').jstree({
        "core": {
            "check_callback": true,
            "multiple": true,
            'data': {
                url: function (node) {
                    if (node.id === '#') {
                        return refreshTree;
                    }

                    return getNode;
                },
                data: function (node) {
                    return {
                        'id': node.id,
                        'searchParameter': $('#search_input').val(),
                        'isSearchRefresh': searchServerRefresh
                    }
                }
            }
        },
        "contextmenu": {
            "items": buildContextMenu
        }
        , "plugins": ["state", "contextmenu", "themes", "wholerow"]
    })
    .on('ready.jstree', function (e, data) {
        setTimeout(function () {
            const instance = $('#jstree').jstree(true);

            if (instance) {
                const savedState = localStorage.getItem('jstree');
                if (savedState) {
                    try {
                        const stateObj = JSON.parse(savedState);
                        instance.set_state(stateObj);

                        if (stateObj.state && stateObj.state.core && stateObj.state.core.selected) {
                            stateObj.state.core.selected.forEach(function (nodeId) {
                                instance.select_node(nodeId, false);
                            });
                        }
                    } catch (e) {
                        console.error('Error restoring tree state:', e);
                    }
                }
                                else {
                    console.warn('Tree state not found in localStorage');
                }
            }

            isInitialLoad = false;
        }, 300);
    });


    $('#jstree').off('close_node.jstree', closeNodeHandler).on('close_node.jstree', closeNodeHandler);
    $('#jstree').off('refresh.jstree', refreshTreeHandler).on('refresh.jstree', refreshTreeHandler);
    $('#jstree').off('open_node.jstree', openNodeHandler).on('open_node.jstree', openNodeHandler);
    $('#jstree').off('dblclick.jstree', dblClickHandler).on('dblclick.jstree', dblClickHandler);



    $("#search_tree").on('click', function () {
        search($('#search_input').val());
    });

    $('#search_input').on('input', function () {
        let value = $(this).val();
        if (value === '') {
            $('#searchForm .fa-w').hide();
            emptySearch = true;

            if (!prevState || jQuery.isEmptyObject(prevState)) {
                prevState = $('#jstree').jstree('get_state');
            }

            $('#jstree').jstree(true).refresh(true);

            setTimeout(() => {
                if (prevState && !jQuery.isEmptyObject(prevState)) {
                    restoreTreeState();
                }
            }, 500);
        }
        else {
            if (value.length >= 2 && value[0] === '"' && value.at(-1) === '"')
                $('#searchForm .fa-w').show();
            else
                $('#searchForm .fa-w').hide();

            clearTimeout(refreshTreeTimeoutId);
            refreshTreeTimeoutId = setTimeout(() => search(value), searchInterval);
        }
    });


    function search(value) {
        if (value === '')
            return;

        clearTimeout(refreshTreeTimeoutId);

        if (window.hasOwnProperty('updateSelectedNodeDataTimeoutId')) {
            clearTimeout(updateSelectedNodeDataTimeoutId);
        }

        if (!prevState || jQuery.isEmptyObject(prevState)) {
            prevState = $('#jstree').jstree('get_state');
        }

        searchClientRefresh = true;
        $('#jstree').hide().jstree(true).refresh(true);
        searchServerRefresh = true;
        $('#jstreeSpinner').removeClass('d-none');
    }

    function restoreTreeState() {
        if (!prevState || jQuery.isEmptyObject(prevState)) return;

        const tree = $('#jstree').jstree(true);
        const currentSelected = tree.get_selected();

        if (prevState.core && prevState.core.open) {
            prevState.core.open.forEach(nodeId => {
                try {
                    tree.open_node(nodeId);
                } catch (e) {
                    console.log('Cannot open node:', nodeId);
                }
            });
        }

        if (currentSelected.length === 0 && prevState.core && prevState.core.selected) {
            prevState.core.selected.forEach(nodeId => {
                try {
                    tree.select_node(nodeId);
                } catch (e) {
                    console.log('Cannot select node:', nodeId);
                }
            });
        }

        prevState = undefined;
    }


}





window.loadEditSensorStatusModal = function (id) {
    $.ajax({
        url: `${editStatusAction}?sensorId=${id}`,
        type: 'GET',
        datatype: 'json',
        async: true,
        success: (viewData) => {
            // An empty answer (the sensor is gone, or is not the user's to edit) leaves the form in place.
            if (!viewData)
                return;

            $('#editSensorStatus_form').replaceWith(viewData);
            $('#editSensorStatus_modal').modal('show');
        }
    });
}


function buildContextMenu(node) {
    var contextMenu = {};

    let curType = getCurrentElementType(node);

    if (curType === NodeType.Disabled)
        return contextMenu;

    let isManager = node.data.jstree.isManager === "True";
    let isMutedState = node.data.jstree.isMutedState;

    let selectedNodes = $('#jstree').jstree(true).get_selected();
    let selectedNodesCount = selectedNodes.length;

    if (selectedNodesCount > 1) {

        if (isManager) {
            if (isMutedState !== undefined && isMutedState !== '') {
                if (!(isMutedState === "True")) {
                    contextMenu["MuteNode"] = {
                        "label": `Mute items for...`,
                        separator_after: true,
                        "action": _ => muteRequest([].concat(selectedNodes))
                    }
                }
                else {
                    contextMenu["UnmuteNode"] = {
                        "label": `Unmute items`,
                        separator_after: true,
                        "action": _ => unmuteRequest([].concat(selectedNodes))
                    }
                }
            }
        }

        // Sensor move (#1722): offered when every selected item is a sensor;
        // the server re-checks the Manager role on every product involved.
        let tree = $('#jstree').jstree(true);
        if (isManager && selectedNodes.every(id => getCurrentElementType(tree.get_node(id)) === NodeType.Sensor)) {
            contextMenu["MoveNodes"] = {
                "label": `Move sensors...`,
                "separator_after": true,
                "action": _ => openMoveSensorsModal([].concat(selectedNodes))
            }
        }

        contextMenu["RemoveNode"] = {
            "label": `Remove items`,
            "action": _ => {
                const maxNames = 20;

                let selectedNodesNames = [];
                for (let i = 0; i < Math.min(selectedNodesCount, maxNames); ++i) {
                    selectedNodesNames.push($('#jstree').jstree().get_node(selectedNodes[i]).data.jstree.title)
                }

                let nodesNamesString = selectedNodesNames.map(escapeHtml).join(', ');
                if (selectedNodesCount > maxNames) {
                    nodesNamesString += ` and other ${selectedNodesCount - maxNames} items`;
                }

                showConfirmationModal(
                    `Remove items`,
                    `Do you really want to remove ${selectedNodesCount} selected items (${nodesNamesString})?`,
                    () => {
                        $.ajax({
                            url: `${removeNodeAction}`,
                            type: 'POST',
                            cache: false,
                            async: true,
                            data: JSON.stringify(selectedNodes),
                            contentType: "application/json"
                        }).done((response) => {
                            updateTreeTimer();

                            let message = escapeHtml(response.responseInfo).replace(/(?:\r\n|\r|\n)/g, '<br>')

                            if (response.errorMessage !== "")
                                message += `<span style="color: red">${escapeHtml(response.errorMessage).replace(/(?:\r\n|\r|\n)/g, '<br>')}</span>`

                            showToast(message);

                            $('#nodeDataPanel').addClass('d-none');
                        });
                    }
                );
            }
        }

        contextMenu["Edit policies"] = {
            "label": `Edit policies`,
            "action": _ => {
                $('#editMultipleInterval_modal').modal('show')
                $('#editMultipleInterval').submit(function () {
                    event.preventDefault();
                    event.stopImmediatePropagation();
                    $('#NodeIds')[0].value = selectedNodes;

                    $.ajax({
                        url: $("#editMultipleInterval").attr("action"),
                        type: 'POST',
                        data: $("#editMultipleInterval").serialize(),
                        datatype: 'json',
                        async: true,
                        success: (response) => {
                            updateTreeTimer();

                            let message = escapeHtml(response.responseInfo).replace(/(?:\r\n|\r|\n)/g, '<br>')

                            if (response.errorMessage !== "")
                                message += `<span style="color: red">${escapeHtml(response.errorMessage).replace(/(?:\r\n|\r|\n)/g, '<br>')}</span>`

                            showToast(message);

                            hideAlertsModal();
                        },
                        error: function (jqXHR) {
                            $('#editMultipleInterval span.field-validation-valid').each(function () {
                                let errFor = $(this).data('valmsgFor');
                                if (jqXHR.responseJSON[errFor] !== undefined) {
                                    $(this).removeClass('field-validation-valid')
                                    $(this).addClass('field-validation-error')
                                    $(this).html(jqXHR.responseJSON[errFor][0]);
                                }
                            })
                        }
                    });
                });
            }
        }

        return contextMenu;
    }

    let isFolder = curType === NodeType.Folder;
    let isSensor = curType === NodeType.Sensor;
    let isProduct = curType === NodeType.Product;

    if (isProduct) {
        contextMenu["AccessKeys"] = {
            "label": "Access keys",
            "separator_after": true,
            "action": _ => showAccessKeysList(node.id, true),
        };

        contextMenu["CopyName"] = {
            "label": "Copy name",
            "separator_after": true,
            "action": _ => copyToClipboard(node.data.jstree.title),
        };

        contextMenu["Export"] = {
            "label": "Export",
            "separator_after": true,
            "action": _ => window.location.href = `${exportNodeAction}?selectedId=${node.id}`,
        };

    }
    else if (!isFolder) {
        contextMenu["CopyPath"] = {
            "label": "Copy path",
            "separator_after": true,
            "action": _ => $.ajax(`${getNodePathAction}?selectedId=${node.id}`, AjaxPost).done(copyToClipboard),
        };
    }

    if (isManager) {
        if (isMutedState !== undefined && isMutedState !== '') {
            if (!(isMutedState === "True")) {
                contextMenu["Mute"] = {
                    "label": `Mute ${getKeyByValue(curType)} for...`,
                    "separator_after": true,
                    "separator_before": true,
                    "action": _ => muteRequest([].concat(node.id))
                }
            }
            else {
                contextMenu["Mute"] = {
                    "label": `Unmute ${getKeyByValue(curType)}`,
                    "separator_after": true,
                    "separator_before": true,
                    "action": _ => unmuteRequest([].concat(node.id))
                }
            }
        }

        if (isFolder || isProduct) {
            contextMenu["Edit"] = {
                "label": `Edit ${getKeyByValue(curType)}`,
                "action": _ => {
                    if (isFolder)
                        window.location.href = `${editFolderAction}?folderId=${node.id}`;

                    if (isProduct)
                        window.location.href = `${editProductAction}?Product=${node.id}`;
                }
            };
        }

        // With several items selected only "Move sensors..." is offered:
        // this entry would move just the right-clicked one.
        if (curType === NodeType.Sensor && selectedNodesCount <= 1) {
            contextMenu["Move"] = {
                "label": `Move sensor...`,
                "action": _ => openMoveSensorsModal([node.id])
            };
        }

        if (!isFolder) {
            contextMenu["RemoveNode"] = {
                "label": `Remove ${getKeyByValue(curType)}`,
                "action": _ => {
                    let type = getKeyByValue(curType);

                    $.when(getFullPathAction(node.id)).done((path) => {
                        showConfirmationModal(
                            `Remove ${type}`,
                            `Do you really want to remove ${escapeHtml(path)}?`,
                            () => {
                                $.ajax({
                                    url: `${removeNodeAction}`,
                                    type: 'POST',
                                    cache: false,
                                    async: true,
                                    data: JSON.stringify([node.id]),
                                    contentType: "application/json"
                                })
                                    .done(() => {
                                        $('#nodeDataPanel').addClass('d-none');

                                        updateTreeTimer();
                                        showToast(`${type} has been removed`);
                                    });
                            }
                        );
                    })
                }
            }
        }

        // A table sensor (#2156) has no value to edit and nothing Grafana can read.
        let isTableSensor = isSensor && node.data.jstree.isTableSensor === "True";

        if (isSensor && !isTableSensor && !(isMutedState === "True")) {
            contextMenu["ChangeStatus"] = {
                "label": `Edit last value`,
                "icon": "/dist/edit.svg",
                "action": _ => {
                    loadEditSensorStatusModal(node.id);
                }
            }
        }

        let isGrafanaEnabled = node.data.jstree.isGrafanaEnabled === "True";
        if (isGrafanaEnabled) {
            contextMenu["Grafana disable"] = {
                "label": `Disable Grafana`,
                "icon": "/dist/grafana.svg",
                "action": _ => grafanaRequest(node, disableGrafanaAction),
            };
        }
        else if (!isTableSensor) {
            contextMenu["Grafana enable"] = {
                "label": `Enable Grafana`,
                "icon": "/dist/grafana.svg",
                "action": _ => grafanaRequest(node, enableGrafanaAction),
            };
        }

        if (!isSensor) {
            var alertsSubmenu = {}

            alertsSubmenu["Export"] = {
                "label": `Export`,
                "icon": "fa-solid fa-upload",
                "action": _ => {
                    if (isFolder)
                        window.location.href = `${exportFolderAlerts}?folderId=${node.id}`;
                    else
                        window.location.href = `${exportAlerts}?selectedId=${node.id}`;
                }
            }

            alertsSubmenu["Import"] = {
                "label": `Import`,
                "icon": "fa-solid fa-download",
                "action": _ => {
                    var $input = $('<input type="file" />');

                    $input.on("change", function () {
                        var file = $(this).prop('files')[0];
                        var fileName = file.name;

                        if (file) {
                            var reader = new FileReader();

                            reader.readAsText(file, "UTF-8");

                            reader.onload = function (evt) {
                                var data = {
                                    "NodeId": node.id,
                                    "FileContent": evt.target.result
                                };

                                $.ajax({
                                    type: 'POST',
                                    data: JSON.stringify(data),
                                    contentType: 'application/json',
                                    url: importAlerts
                                }).done((errorMessage) => {
                                    if (errorMessage) {
                                        showToast(escapeHtml(errorMessage).replace(/(?:\r\n|\r|\n)/g, '<br>'), "Importing error!");
                                    }
                                    else {
                                        showToast(`Alerts have been successfully imported.`);
                                    }
                                });
                            }

                            reader.onerror = function () {
                                showToast(`There is some errors while reading the file '${escapeHtml(fileName)}'.`, "Error!");
                            }
                        }
                    });

                    $input.trigger('click');
                }
            }

            contextMenu["Alerts"] = {
                "label": "Alerts",
                "separator_before": true,
                "submenu": alertsSubmenu,
            };
        }

        // #1455: template mutation is admin-only — the context entry renders for
        // admins only (curUserIsAdmin comes from Views/Tree/_Layout.cshtml), so a
        // non-admin manager never reaches a form whose Save answers 401.
        if (isSensor && curUserIsAdmin) {
            contextMenu["AlertTemplate"] = {
                "label": `Add alert template...`,
                separator_before: true,
                "action": _ => {
                    $.ajax(`${getNodePathAction}?selectedId=${node.id}`, AjaxPost).done((path) => {
                        window.location = `${createAlertTemplate}?id=${node.id}`;
                    });
                }
            }
        }
    }

    return contextMenu;
}


function isFolder(node) {
    return node.icon.includes("fa-folder");
}

function unmuteRequest(selectedNodes) {
    return $.ajax({
        url: `${unmuteAction}`,
        type: 'POST',
        cache: false,
        async: true,
        data: JSON.stringify(selectedNodes),
        contentType: "application/json"
    }).done(() => {
        updateTreeTimer();
        if (window.hasOwnProperty('updateSelectedNodeData')) {
            updateSelectedNodeData();
        }
    });
}

function muteRequest(selectedNodes) {
    return $.ajax({
        url: `${muteAction}`,
        type: 'POST',
        cache: false,
        async: true,
        data: JSON.stringify(selectedNodes),
        success: (v) => $("#ignoreNotificatios_partial").html(v),
        contentType: "application/json",
    }).done(() => $('#ignoreNotifications_modal').modal('show'))
}

function grafanaRequest(node, action) {
    return $.ajax(`${action}?selectedId=${node.id}`, AjaxPost).done(updateTreeTimer);
}

function getFullPathAction(nodeId) {
    return $.ajax(`${getNodePathAction}?selectedId=${nodeId}&isFullPath=true`, AjaxPost);
}

function getCurrentElementType(node) {
    if (node.id.includes('disabled'))
        return NodeType.Disabled;

    if (node.parents.length === 1 && isFolder(node))
        return NodeType.Folder;

    if ((node.parents.length === 1 && !isFolder(node)) ||
        (node.parents.length === 2 && isFolder($('#jstree').jstree().get_node(node.parents[0]))))
        return NodeType.Product;

    if (node.li_attr.class !== undefined && node.li_attr.class.includes("jstree-leaf"))
        return NodeType.Sensor;

    return NodeType.Node;
}

function getKeyByValue(type) {
    return Object.keys(NodeType).find(key => NodeType[key] === type).toLowerCase();
}

let _lastStatus;

window.changeTreeActivity = function (activityStatus) {

    if (_lastStatus == activityStatus)
        return;

    //do not replase INVISIBLE by NOTACTIVE
    if (_lastStatus == Status.INVISIBLE && activityStatus == Status.NOTACTIVE)
        return;

    _lastStatus = activityStatus;
    //console.log('changeTreeActivity: ' + activityStatus);

    if (window.refreshTreeTimeoutId) {
        clearTimeout(window.refreshTreeTimeoutId);
    }

    // N minutes
    if (activityStatus === Status.INVISIBLE) {
        console.log(getLogTime() + ' - changeTreeActivity: Status.INVISIBLE: update every ' + invisibleUpdatePeriod + ' min');
        currentTreeInterval = invisibleUpdatePeriod * 60 * 1000; //update tree every 3min
        window.refreshTreeTimeoutId = setTimeout(window.updateTreeTimer, currentTreeInterval);
        return;
    }


        //work interval
    if (activityStatus === Status.ACTIVE) {
        let updateTreeInterval = getCurrentUpdateTreeInterval();
        console.log(getLogTime() + ' - changeTreeActivity: Status.ACTIVE: Status.ACTIVE: update every ' + updateTreeInterval + ' sec');
        currentTreeInterval = updateTreeInterval;
        window.updateTreeTimer();
        return;
    }


    //N minutes
    if (activityStatus === Status.NOTACTIVE) {
        console.log(getLogTime()  + ' - changeTreeActivity: Status.NOTACTIVE: update every ' + inactiveUpdatePeriod + ' min');
        currentTreeInterval = inactiveUpdatePeriod * 60 * 1000; //update tree every 3min
        window.refreshTreeTimeoutId = setTimeout(window.updateTreeTimer, currentTreeInterval);
        return;
    }
}

function getLogTime() {
    const now = new Date();
    const timePart = now.toTimeString().split(' ')[0];
    const milliseconds = now.getMilliseconds().toString().padStart(3, '0');
    return `${timePart}.${milliseconds}`;
}




